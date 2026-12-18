using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.Serialization.Formatters.Binary;
using System.Security.Cryptography;
using HarmonyLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Guards <c>SaveLoadManager.SaveGame(bool)</c> while a guest plays in the host world. Automatic, sleep and
    /// manual saves all pass through this method. Recheck the session on each call so disconnect restores local saving.
    /// </summary>
    public static class SavePatches
    {
        private static FieldInfo _saveOwner, _saveBusy;
        private static bool _requestCargoCheckpoint;
        private static object _cargoCheckpointIterator;
        private static int _cargoCheckpointSlot;
        private static bool _writingCargoCheckpoint;
        private sealed class EmbeddedNativeSave
        {
            public readonly WorldServerHost Host;
            public readonly long DiceRevision;
            public readonly int Slot;

            public EmbeddedNativeSave(WorldServerHost host, long diceRevision)
            {
                Host = host;
                DiceRevision = diceRevision;
                Slot = SaveSlots.currentSlot;
            }
        }

        internal sealed class MenuWorldSave
        {
            internal readonly int Slot = SaveSlots.currentSlot;
            internal bool Bound, Written, Finished;
            internal string Failure = "";
        }

        private static readonly ConditionalWeakTable<object, MenuWorldSave> MenuWorldSaves =
            new ConditionalWeakTable<object, MenuWorldSave>();
        private static MenuWorldSave _nextMenuWorldSave, _activeMenuWorldSave;

        // Bind this request to the exact native iterator. A prior save, an unrelated
        // autosave and an aborted coroutine cannot authorize tearing down a host.
        internal static MenuWorldSave StartMenuWorldSave()
        {
            if (!CargoSaveReady || WorldSaveBusy || SaveLoadManager.instance == null)
                return null;
            var ticket = new MenuWorldSave();
            _nextMenuWorldSave = ticket;
            try { SaveLoadManager.instance.SaveGame(compressed: true); }
            finally { _nextMenuWorldSave = null; }
            return ticket.Bound ? ticket : null;
        }

        private struct SaveStepState
        {
            public bool CargoCheckpoint;
            public EmbeddedNativeSave Embedded;
            public MenuWorldSave MenuSave;
        }

        private static readonly ConditionalWeakTable<object, EmbeddedNativeSave> EmbeddedNativeSaves =
            new ConditionalWeakTable<object, EmbeddedNativeSave>();
        private static EmbeddedNativeSave _nextEmbeddedNativeSave, _activeEmbeddedNativeSave;
        private static readonly HashSet<int> FailedSlots = new HashSet<int>();
        internal static bool StagedLoadReady { get; private set; }
        internal static bool CargoSaveReady { get; private set; }
        internal static int EmbeddedFallbackSaveSeq { get; private set; }
        internal static bool WorldSaveBusy => SaveLoadManager.instance != null &&
            _saveBusy != null && (bool)_saveBusy.GetValue(SaveLoadManager.instance);

        // A failed write may have left a nonempty, incomplete primary file.
        internal static bool CurrentSlotSaveFailed => FailedSlots.Contains(SaveSlots.currentSlot);

        public static void Apply(Harmony harmony)
        {
            bool save = TryPatch(harmony, typeof(SaveLoadManager), "SaveGame", new[] { typeof(bool) }, nameof(PreSaveGame));
            TryPatch(harmony, typeof(SaveLoadManager), nameof(SaveLoadManager.LoadGame), new[] { typeof(int) }, nameof(PreLoadGame));
            Plugin.Logger.LogInfo("[SavePatches] Save patch (guest does not write host world): SaveGame=" + save);
            SailwindCoop.Runtime.PatchHealth.Report("Save", save ? 1 : 0, 1);
        }

        internal static void ApplyStagedLoad(Harmony harmony)
        {
            var load = AccessTools.DeclaredMethod(typeof(SaveLoadManager), nameof(SaveLoadManager.LoadGame), new[] { typeof(int) });
            if (load == null) throw new MissingMethodException("Could not bind SaveLoadManager.LoadGame");
            harmony.Patch(load, transpiler: new HarmonyMethod(typeof(SavePatches), nameof(ReadStagedWorld)));
            StagedLoadReady = true;
            PatchHealth.Report("Guest world load", 1, 1);
        }

        private static IEnumerable<CodeInstruction> ReadStagedWorld(IEnumerable<CodeInstruction> instructions)
        {
            var code = instructions.ToList();
            var currentPath = AccessTools.DeclaredMethod(typeof(SaveSlots), nameof(SaveSlots.GetCurrentSavePath));
            var calls = code.Where(instruction => instruction.Calls(currentPath)).ToList();
            if (calls.Count != 1) throw new InvalidOperationException("Could not match the guest world load path");
            calls[0].operand = AccessTools.DeclaredMethod(typeof(SavePatches), nameof(WorldReadPath));
            return code;
        }

        private static string WorldReadPath()
        {
            CoopBehaviour coop = CoopBehaviour.Instance;
            if (coop != null)
            {
                string ded = coop.GetDedicatedStagedLoadPath();
                if (ded != null) return ded;
                string p2p = coop.SaveTransfer != null ? coop.SaveTransfer.GetStagedLoadPath() : null;
                if (p2p != null) return p2p;
            }
            return CurrentWorldPath();
        }

        internal static string ResolveSlotSavePath(int slot)
        {
            string raw = SaveSlots.GetSlotSavePath(slot);
            if (slot == CoopSettingsLogic.DedicatedCoopSaveSlot && !string.IsNullOrEmpty(raw))
                return LocalInstanceSlot.FormatSlotFileName(raw, LocalInstanceSlot.CurrentSlot);
            return raw;
        }

        internal static string ResolveSlotBackupPath(int slot, int backupIndex)
        {
            string raw = SaveSlots.GetBackupPath(slot, backupIndex);
            if (slot == CoopSettingsLogic.DedicatedCoopSaveSlot && !string.IsNullOrEmpty(raw))
                return LocalInstanceSlot.FormatSlotFileName(raw, LocalInstanceSlot.CurrentSlot);
            return raw;
        }

        internal static string CurrentWorldPath()
        {
            string primary = ResolveSlotSavePath(SaveSlots.currentSlot);
            try
            {
                string directory = Path.GetDirectoryName(primary);
                if (!File.Exists(primary) || !Directory.EnumerateFiles(directory,
                    Path.GetFileName(primary) + ".coopsave-*").Any()) return primary;
                string checkpoint = CargoCheckpointPath(primary);
                if (File.Exists(checkpoint)) return checkpoint;
            }
            catch (Exception error) { Plugin.Logger.LogWarning("[SavePatches] Co-op checkpoint lookup: " + error.Message); }
            return primary;
        }

        private static string _cachedHashPrimary;
        private static long _cachedHashTicks;
        private static long _cachedHashLength = -1;
        private static string _cachedHashHex;

        private static string CargoCheckpointPath(string primary)
        {
            var info = new FileInfo(primary);
            long ticks = info.Exists ? info.LastWriteTimeUtc.Ticks : 0L;
            long len = info.Exists ? info.Length : -1L;
            if (len >= 0 && string.Equals(_cachedHashPrimary, primary, StringComparison.Ordinal) &&
                _cachedHashTicks == ticks && _cachedHashLength == len && _cachedHashHex != null)
            {
                return _cachedHashHex;
            }
            string computed;
            using (var stream = File.OpenRead(primary))
            using (var hash = SHA256.Create())
                computed = AtomicSaveFile.VanillaCargoCheckpointPath(primary, hash.ComputeHash(stream));
            _cachedHashPrimary = primary;
            _cachedHashTicks = ticks;
            _cachedHashLength = len;
            _cachedHashHex = computed;
            return computed;
        }

        internal static void SaveCargoCheckpoint()
        {
            if (!CargoSaveReady || !StagedLoadReady || WorldSaveBusy || SaveLoadManager.instance == null ||
                !SaveLoadManager.readyToSave || GameState.inBed || GameState.currentShipyard) return;
            _requestCargoCheckpoint = true;
            try { SaveLoadManager.instance.SaveGame(compressed: true); }
            finally { _requestCargoCheckpoint = false; }
        }

        internal static void ApplyRecovery(Harmony harmony)
        {
            var method = AccessTools.DeclaredMethod(typeof(SaveLoadManager), "DoSaveGame", new[] { typeof(bool) });
            var moveNext = method == null ? null : AccessTools.EnumeratorMoveNext(method);
            _saveOwner = moveNext?.DeclaringType?.GetField("<>4__this", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            _saveBusy = AccessTools.DeclaredField(typeof(SaveLoadManager), "busy");
            if (moveNext == null || moveNext.ReturnType != typeof(bool) ||
                _saveOwner?.FieldType != typeof(SaveLoadManager) || _saveBusy?.FieldType != typeof(bool))
                throw new MissingMethodException("Could not bind SaveLoadManager.DoSaveGame iterator and busy flag");

            harmony.Patch(moveNext, prefix: new HarmonyMethod(typeof(SavePatches), nameof(BeginSaveStep)),
                finalizer: new HarmonyMethod(typeof(SavePatches), nameof(FinishSave)));
            PatchHealth.Report("Save recovery", 1, 1);
            CargoSaveReady = PatchHealth.Install("World save write", () => {
                harmony.Patch(moveNext, transpiler: new HarmonyMethod(typeof(SavePatches), nameof(StageWorldSave)));
                harmony.Patch(method, postfix: new HarmonyMethod(typeof(SavePatches), nameof(BindSaveIterator)));
                PatchHealth.Report("World save write", 1, 1);
            }, message => Plugin.Logger.LogWarning("[SavePatches] " + message));
        }

        private static void BindSaveIterator(IEnumerator __result)
        {
            try
            {
                var permission = _nextEmbeddedNativeSave;
                _nextEmbeddedNativeSave = null;
                if (__result == null) return;
                if (permission != null) EmbeddedNativeSaves.Add(__result, permission);
                var menuSave = _nextMenuWorldSave;
                _nextMenuWorldSave = null;
                if (menuSave != null)
                {
                    MenuWorldSaves.Add(__result, menuSave);
                    menuSave.Bound = true;
                }
                if (!_requestCargoCheckpoint) return;
                _cargoCheckpointIterator = __result;
                _cargoCheckpointSlot = SaveSlots.currentSlot;
            }
            catch { }
        }

        private static void BeginSaveStep(object __instance, out SaveStepState __state)
        {
            __state = new SaveStepState
            {
                CargoCheckpoint = _writingCargoCheckpoint,
                Embedded = _activeEmbeddedNativeSave,
                MenuSave = _activeMenuWorldSave,
            };
            _writingCargoCheckpoint = ReferenceEquals(__instance, _cargoCheckpointIterator);
            EmbeddedNativeSaves.TryGetValue(__instance, out _activeEmbeddedNativeSave);
            MenuWorldSaves.TryGetValue(__instance, out _activeMenuWorldSave);
        }

        private static IEnumerable<CodeInstruction> StageWorldSave(IEnumerable<CodeInstruction> instructions)
        {
            var code = instructions.ToList();
            var rotate = AccessTools.DeclaredMethod(typeof(SaveSlots), nameof(SaveSlots.PushBackups));
            var formatter = typeof(BinaryFormatter).GetConstructor(Type.EmptyTypes);
            var path = AccessTools.DeclaredMethod(typeof(SaveSlots), nameof(SaveSlots.GetCurrentSavePath));
            var create = AccessTools.DeclaredMethod(typeof(File), nameof(File.Create), new[] { typeof(string) });
            var serialize = AccessTools.DeclaredMethod(typeof(BinaryFormatter), nameof(BinaryFormatter.Serialize), new[] { typeof(Stream), typeof(object) });
            var close = AccessTools.DeclaredMethod(typeof(Stream), nameof(Stream.Close));
            int start = code.FindIndex(instruction => instruction.Calls(rotate));
            if (start < 0 || start + 9 >= code.Count ||
                code[start + 1].opcode != OpCodes.Newobj || !Equals(code[start + 1].operand, formatter) ||
                !code[start + 2].Calls(path) || !code[start + 3].Calls(create) ||
                !code[start + 4].IsStloc() || !code[start + 5].IsLdloc() || !code[start + 6].IsLdloc() ||
                !code[start + 7].Calls(serialize) || !code[start + 8].IsLdloc() || !code[start + 9].Calls(close) ||
                !Equals(code[start + 4].operand, code[start + 5].operand) ||
                !Equals(code[start + 4].operand, code[start + 8].operand) ||
                code.GetRange(start + 1, 9).Any(instruction => instruction.labels.Count != 0 || instruction.blocks.Count != 0))
                throw new InvalidOperationException("Could not match the original world save write");

            // Preserve the original branch target and load the same SaveContainer local.
            var original = code[start];
            original.opcode = code[start + 6].opcode;
            original.operand = code[start + 6].operand;
            code.RemoveRange(start + 1, 9);
            code.Insert(start + 1, new CodeInstruction(OpCodes.Call, AccessTools.DeclaredMethod(typeof(SavePatches), nameof(WriteWorld))));
            return code;
        }

        private static void WriteWorld(object data)
        {
            var coopSave = CoopBehaviour.Instance;
            bool embeddedWorld = coopSave != null && coopSave.IsInOwnHostedBubbleWorld;
            if (embeddedWorld || _activeEmbeddedNativeSave != null)
            {
                var server = embeddedWorld ? coopSave.EmbeddedHost?.Host : null;
                var permission = _activeEmbeddedNativeSave;
                if (server == null || permission == null || !ReferenceEquals(server, permission.Host) ||
                    SaveSlots.currentSlot != permission.Slot || !IsNativeDiceRevisionCurrent(server, permission.DiceRevision))
                    throw new EmbeddedHostedOnlySaveException();
            }
            if (data is SaveContainer liveContainer && coopSave != null && coopSave.IsInOwnHostedBubbleWorld)
            {
                var excludedIds = coopSave.Items != null ? coopSave.Items.CollectRemotePersonalSaveExclusionIds() : null;
                var curBoat = GameState.currentBoat;
                SaveableObject boatSo = curBoat != null ? curBoat.GetComponentInParent<SaveableObject>() : null;
                bool aboardClone = boatSo != null && boatSo.sceneIndex >= DynamicBoatCloneManager.FirstClonedSceneIndex;
                ClientBootstrapSynthesizer.StripDynamicClonesFromSaveContainer(liveContainer, excludedIds, forceRemapPlayer: aboardClone);
            }

            ItemSync.Instance?.ValidateClassicCarrierSave(data as SaveContainer);
            ShipyardSync.Instance?.ValidateClassicRentalSave(data as SaveContainer);
            int slot = SaveSlots.currentSlot;
            var menuSave = _activeMenuWorldSave;
            if (menuSave != null && menuSave.Slot != slot)
                throw new InvalidOperationException("The selected save slot changed before writing.");
            var formatter = new BinaryFormatter();
            string primary = ResolveSlotSavePath(slot);
            if (_writingCargoCheckpoint)
            {
                if (slot != _cargoCheckpointSlot) throw new InvalidOperationException("Co-op checkpoint slot changed");
                // A new slot needs a base save, which also participates in the
                // per-slot writer protocol. Choose the target while holding the lease.
                using (AtomicSaveFile.AcquireVanillaSlotWriter(primary))
                {
                    string target = File.Exists(primary) ? CargoCheckpointPath(primary) : primary;
                    AtomicSaveFile.Write(target, stream => formatter.Serialize(stream, data), preserveBackup: true);
                }
            }
            else
            {
                void ClearCargoCheckpoints() => PatchGuard.Run(() => {
                    if (string.Equals(_cachedHashPrimary, primary, StringComparison.Ordinal))
                        _cachedHashHex = null;
                    string dir = Path.GetDirectoryName(primary);
                    if (!string.IsNullOrEmpty(dir))
                    {
                        foreach (string old in Directory.EnumerateFiles(dir, Path.GetFileName(primary) + ".coopsave-*"))
                        {
                            try { File.Delete(old); } catch { }
                        }
                    }
                }, error => Plugin.Logger.LogWarning("[SavePatches] Co-op checkpoint cleanup: " + error.Message));
                AtomicSaveFile.WriteWorld(primary, index => ResolveSlotBackupPath(slot, index),
                    stream => formatter.Serialize(stream, data), ClearCargoCheckpoints);
                if (menuSave != null) menuSave.Written = true;
            }
            if (data is SaveContainer saved)
            {
                PatchGuard.Run(() => ItemSync.Instance?.AfterCargoWorldWrite(saved),
                    error => Plugin.Logger.LogWarning("[SavePatches] Cargo confirmation: " + error.Message));
                PatchGuard.Run(() => ShipyardSync.Instance?.AfterClassicRentalWorldWrite(saved),
                    error => Plugin.Logger.LogWarning("[SavePatches] Rental confirmation: " + error.Message));
            }
        }

        private static bool IsNativeDiceRevisionCurrent(WorldServerHost server, long expectedRevision)
        {
            long revision = server.Economy.ReadDiceSaveRevision(out bool unsettled);
            return EconomyEngine.CanWriteNativeDiceSnapshot(expectedRevision, revision, unsettled);
        }

        private sealed class EmbeddedHostedOnlySaveException : Exception { }

        private static Exception FinishSave(object __instance, ref bool __result, Exception __exception, SaveStepState __state)
        {
            bool checkpoint = ReferenceEquals(__instance, _cargoCheckpointIterator);
            _writingCargoCheckpoint = __state.CargoCheckpoint;
            var menuSave = _activeMenuWorldSave;
            _activeEmbeddedNativeSave = __state.Embedded;
            _activeMenuWorldSave = __state.MenuSave;
            if (__exception != null || !__result)
            {
                EmbeddedNativeSaves.Remove(__instance);
                if (menuSave != null)
                {
                    menuSave.Failure = __exception?.Message ?? "";
                    menuSave.Finished = true;
                    MenuWorldSaves.Remove(__instance);
                }
            }
            if (checkpoint && (__exception != null || !__result)) _cargoCheckpointIterator = null;
            try
            {
                if (__exception != null)
                {
                    int slot = SaveSlots.currentSlot;
                    if (!checkpoint) FailedSlots.Add(slot);
                    // Act on the manager that owned this iterator, even if the singleton changed.
                    var owner = _saveOwner.GetValue(__instance) as SaveLoadManager;
                    if (owner != null) _saveBusy.SetValue(owner, false);
                    if (__exception is EmbeddedHostedOnlySaveException)
                    {
                        __result = false;
                        CoopBehaviour.Notice(HostedDiceChangedNotice);
                        Plugin.Logger?.LogInfo("[SavePatches] " + HostedDiceChangedNotice);
                        return null; // End the iterator without an error from this intended skip.
                    }
                    Plugin.Logger.LogError("[SavePatches] Save failed in slot " + slot +
                        "; another save can be attempted. " + __exception);
                }
                else if (!__result && !checkpoint)
                {
                    FailedSlots.Remove(SaveSlots.currentSlot);
                }
            }
            catch (Exception e) { Plugin.Logger.LogError("[SavePatches] Save recovery failed: " + e); }
            return __exception;
        }

        /// <summary>True while in a client/dedicated session or an unpromoted host world copy — saving the world locally is suppressed.</summary>
        private static bool GuestConnected()
        {
            var coop = CoopBehaviour.Instance;
            if (coop != null && coop.IsDedicatedActive && !coop.IsInOwnHostedBubbleWorld) return true;
            var net = coop != null ? coop.Net : null;
            if (net != null && net.Role == Role.Client && net.State != LinkState.Idle) return true;
            return coop != null && !coop.IsInOwnHostedBubbleWorld && coop.PendingJoinLeavesHostCopy && (net == null || net.Role != Role.Host);
        }

        private static bool TryPatch(Harmony harmony, Type type, string method, Type[] args, string prefixName)
        {
            try
            {
                var mi = type.GetMethod(method, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, args, null);
                if (mi == null) return false;
                var prefix = new HarmonyMethod(typeof(SavePatches).GetMethod(prefixName, BindingFlags.Static | BindingFlags.NonPublic));
                harmony.Patch(mi, prefix: prefix);
                return true;
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[SavePatches] " + method + ": " + e.Message);
                return false;
            }
        }

        private static void PreLoadGame()
        {
            try
            {
                ShipyardSync.BeforeRentalWorldLoad();
                DynamicBoatCloneManager.OnBeforeLoadGame();
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[SavePatches] PreLoadGame: " + e.Message); }
        }

        // Return false to skip vanilla SaveGame on a connected guest or hosted bubble world.
        private static bool PreSaveGame()
        {
            _nextEmbeddedNativeSave = null;
            if (ShipyardSync.RentalRecoveryBlocked)
            {
                CoopBehaviour.Notice(ShipyardSync.RentalRecoveryNotice);
                return false;
            }
            try
            {
                CoopBehaviour coop = CoopBehaviour.Instance;
                // There must be no background vanilla write after the exit has been
                // committed. Only the exact native save requested by the exit can run.
                if (coop != null && coop.ReturningToMainMenu && _nextMenuWorldSave == null) return false;
                if (coop != null && coop.SaveTransfer != null && coop.SaveTransfer.ProtectLocalSlot) return false;
                if (coop != null && coop.IsInOwnHostedBubbleWorld)
                    return PrepareEmbeddedBubbleWorldForVanillaSave(coop);
                if (GuestConnected())
                {
                    if (coop != null && coop.IsDedicatedActive && !coop.IsInOwnHostedBubbleWorld &&
                        GameState.playing && !GameState.currentlyLoading)
                    {
                        coop.Dedicated?.FlushCharacterState(force: true);
                    }
                    // Don't write the host's world to the guest's disk; persist the guest's CHARACTER when active profile matches.
                    if (GameState.playing && !GameState.currentlyLoading &&
                        (coop == null || coop.CanSaveActiveClientProfile))
                    {
                        if (CoopProfile.SaveFromGame())
                            Plugin.Logger.LogInfo("[SavePatches] Host world not saved; guest character profile was written");
                        else
                            Plugin.Logger.LogWarning("[SavePatches] Host world not saved; guest character profile was not written");
                    }
                    return false;
                }
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[SavePatches] PreSaveGame: " + e.Message); }
            return true;
        }

        private const string HostedDiceSaveNotice = "Hosted data kept. Vanilla slot skipped while dice funds are unsettled.";
        private const string HostedDiceChangedNotice = "Hosted data kept. Vanilla slot skipped because its save snapshot is no longer current.";
        private const string EmbeddedSaveErrorPrefix = "Vanilla slot not saved: ";

        private static bool PrepareEmbeddedBubbleWorldForVanillaSave(CoopBehaviour coop)
        {
            try
            {
                if (!GameState.playing || GameState.currentlyLoading || GameState.recovering || GameState.currentShipyard != null)
                    return false;
                var host = coop.EmbeddedHost;
                if (host == null || !host.IsRunning) return false;

                var server = host.Host;
                if (server == null) return false;
                long before = server.Economy.ReadDiceSaveRevision(out bool wasUnsettled);
                bool nativeReady = CargoSaveReady;
                if (nativeReady || wasUnsettled)
                {
                    host.FlushNetworkAndWriteCheckpoint(coop.Dedicated);
                    if (!ReferenceEquals(server, host.Host)) return false;
                    // The last host tick can settle funds after the local client's final poll.
                    long after = server.Economy.ReadDiceSaveRevision(out bool unsettled);
                    if (unsettled)
                    {
                        CoopBehaviour.Notice(HostedDiceSaveNotice);
                        Plugin.Logger?.LogInfo("[SavePatches] " + HostedDiceSaveNotice);
                        return false;
                    }
                    if (nativeReady && !wasUnsettled &&
                        EconomyEngine.CanWriteNativeDiceSnapshot(before, after, unsettled))
                    {
                        ClearEmbeddedSaveNotice();
                        Plugin.Logger?.LogInfo("[SavePatches] Embedded bubble world checkpoint flushed; saving live owner slot (dynamic clones stripped for vanilla compatibility).");
                        _nextEmbeddedNativeSave = new EmbeddedNativeSave(server, after);
                        return true;
                    }
                }

                host.SyncWorldToSave(localClient: coop.Dedicated);
                FailedSlots.Remove(SaveSlots.currentSlot);
                EmbeddedFallbackSaveSeq++;
                ClearEmbeddedSaveNotice();
                Plugin.Logger?.LogInfo("[SavePatches] Embedded bubble world synced safely via exporter fallback (dynamic clones stripped for vanilla compatibility).");
            }
            catch (Exception e)
            {
                // In this mode a failed checkpoint/export must never fall through to the vanilla writer.
                CoopBehaviour.Notice(EmbeddedSaveErrorPrefix + e.Message);
                Plugin.Logger?.LogWarning("[SavePatches] Embedded save: " + e.Message);
            }
            return false;
        }

        private static void ClearEmbeddedSaveNotice()
        {
            string notice = CoopBehaviour.LastNotice;
            if (notice == HostedDiceSaveNotice || notice == HostedDiceChangedNotice ||
                notice.StartsWith(EmbeddedSaveErrorPrefix, StringComparison.Ordinal))
                CoopBehaviour.ClearNotice();
        }
    }
}
