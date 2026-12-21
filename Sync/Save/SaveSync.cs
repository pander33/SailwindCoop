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
        private static readonly NativeSaveBusyOwners SaveBusyOwners = new NativeSaveBusyOwners();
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
            internal readonly int Slot;
            private Func<bool> _canWrite;
            internal bool Bound, Written, Finished, Cancelled;
            internal string Failure = "";

            internal MenuWorldSave(int slot, Func<bool> canWrite)
            {
                Slot = slot;
                _canWrite = canWrite ?? throw new ArgumentNullException(nameof(canWrite));
            }

            internal bool OwnsSlotRecovery(int slot) => Slot == slot && _canWrite?.Invoke() == true;
            internal void ReleaseApproval() => _canWrite = null;

            internal void EnsureWriteAllowed(int slot)
            {
                if (!OwnsSlotRecovery(slot))
                    throw new StaleMenuWorldSaveException();
            }
        }

        private sealed class StaleMenuWorldSaveException : InvalidOperationException
        {
            internal const string Detail = "The selected world, slot or session changed before writing.";
            internal StaleMenuWorldSaveException() : base(Detail) { }
        }

        private static readonly ConditionalWeakTable<object, MenuWorldSave> MenuWorldSaves =
            new ConditionalWeakTable<object, MenuWorldSave>();
        private static MenuWorldSave _nextMenuWorldSave, _activeMenuWorldSave;

        // Bind this request to the exact native iterator. A prior save, an unrelated
        // autosave and an aborted coroutine cannot authorize tearing down a host.
        internal static MenuWorldSave StartMenuWorldSave(Func<bool> canWrite)
        {
            if (!CargoSaveReady || WorldSaveBusy || SaveLoadManager.instance == null)
                return null;
            var ticket = new MenuWorldSave(SaveSlots.currentSlot, canWrite);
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
            public bool SkipRetiredStep;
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
            var backupPath = AccessTools.DeclaredMethod(typeof(SaveSlots), nameof(SaveSlots.GetBackupPath), new[] { typeof(int), typeof(int) });
            var nativeOpen = AccessTools.DeclaredMethod(typeof(File), nameof(File.Open), new[] { typeof(string), typeof(FileMode) });
            var opens = code.Where(instruction => instruction.Calls(nativeOpen)).ToList();
            int open = opens.Count == 1 ? code.IndexOf(opens[0]) : -1;
            if (open < 2 || code.Count(instruction => instruction.Calls(currentPath)) != 1 ||
                code.Count(instruction => instruction.Calls(backupPath)) != 1 ||
                code[open - 2].opcode != OpCodes.Ldloc_0 || code[open - 1].opcode != OpCodes.Ldc_I4_3 ||
                code[open].blocks.Count != 0)
                throw new InvalidOperationException("Could not match the native world file open");

            // Both native branches still yield their original path and mode. Pass
            // the backup number at the Open call so nonzero backups bypass our router.
            var backupNumber = new CodeInstruction(OpCodes.Ldarg_1);
            backupNumber.labels.AddRange(code[open].labels);
            code[open].labels.Clear();
            code[open].operand = AccessTools.DeclaredMethod(typeof(SavePatches), nameof(OpenWorldReadFile));
            code.Insert(open, backupNumber);
            return code;
        }

        private static FileStream OpenWorldReadFile(string nativePath, FileMode mode, int backupIndex)
        {
            if (backupIndex != 0) return File.Open(nativePath, mode);
            CoopBehaviour coop = CoopBehaviour.Instance;
            if (coop != null)
            {
                string ded = coop.GetDedicatedStagedLoadPath();
                if (ded != null) return File.Open(ded, mode);
                string p2p = coop.SaveTransfer != null ? coop.SaveTransfer.GetStagedLoadPath() : null;
                if (p2p != null) return File.Open(p2p, mode);
            }
            return OpenVanillaSlotRead(InstanceSlotPath(nativePath, SaveSlots.currentSlot), mode);
        }

        private static string InstanceSlotPath(string raw, int slot)
            => slot == CoopSettingsLogic.DedicatedCoopSaveSlot && !string.IsNullOrEmpty(raw)
                ? LocalInstanceSlot.FormatSlotFileName(raw, LocalInstanceSlot.CurrentSlot) : raw;

        internal static string ResolveSlotSavePath(int slot)
            => InstanceSlotPath(SaveSlots.GetSlotSavePath(slot), slot);

        internal static string ResolveSlotBackupPath(int slot, int backupIndex)
            => InstanceSlotPath(SaveSlots.GetBackupPath(slot, backupIndex), slot);

        internal static FileStream OpenCurrentWorldRead()
            => OpenVanillaSlotRead(ResolveSlotSavePath(SaveSlots.currentSlot), FileMode.Open);

        internal static FileStream OpenPinnedWorldRead(int saveSlot)
            => OpenVanillaSlotRead(ResolveSlotSavePath(saveSlot), FileMode.Open);

        private static FileStream OpenVanillaSlotRead(string primary, FileMode mode)
            => AtomicSaveFile.OpenVanillaSlotRead(primary, mode,
                error => Plugin.Logger?.LogWarning("[SavePatches] Co-op checkpoint lookup: " + error.Message));

        private static string CargoCheckpointPath(string primary)
        {
            using (var stream = File.OpenRead(primary))
            using (var hash = SHA256.Create())
                return AtomicSaveFile.VanillaCargoCheckpointPath(primary, hash.ComputeHash(stream));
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

        private static void BindSaveIterator(SaveLoadManager __instance, IEnumerator __result)
        {
            try
            {
                var permission = _nextEmbeddedNativeSave;
                _nextEmbeddedNativeSave = null;
                if (__result == null) return;
                SaveBusyOwners.Bind(__result, __instance);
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

        private static bool BeginSaveStep(object __instance, ref bool __result, out SaveStepState __state)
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

            var menuSave = _activeMenuWorldSave;
            // Keep the weak menu ticket after closure so an unexpectedly late
            // MoveNext cannot take the ordinary (unapproved) save path.
            if (menuSave?.Finished == true)
            {
                __state.SkipRetiredStep = true;
                __result = false;
                return false;
            }
            if (!SaveBusyOwners.IsBound(__instance))
                SaveBusyOwners.Bind(__instance, _saveOwner.GetValue(__instance) as SaveLoadManager);
            if (menuSave != null && (!menuSave.OwnsSlotRecovery(SaveSlots.currentSlot) || !SaveBusyOwners.Start(__instance)))
            {
                menuSave.Cancelled = true;
                __result = false;
                return false;
            }
            if (menuSave == null && !SaveBusyOwners.Start(__instance) && SaveBusyOwners.HasManager(__instance))
            {
                __state.SkipRetiredStep = true;
                __result = false;
                return false;
            }
            return true;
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
            int slot = SaveSlots.currentSlot;
            var menuSave = _activeMenuWorldSave;
            menuSave?.EnsureWriteAllowed(slot);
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
                AtomicSaveFile.WriteWorld(primary, index => ResolveSlotBackupPath(slot, index),
                    stream => formatter.Serialize(stream, data),
                    () => AtomicSaveFile.PruneVanillaCargoCheckpoints(primary));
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
            if (__state.SkipRetiredStep)
            {
                if (checkpoint) _cargoCheckpointIterator = null;
                __result = false;
                return null;
            }
            bool menuFinished = menuSave != null && (__exception != null || !__result);
            if (__exception != null || !__result)
            {
                EmbeddedNativeSaves.Remove(__instance);
                if (menuSave != null)
                {
                    menuSave.Failure = __exception?.Message ??
                        (menuSave.Cancelled ? StaleMenuWorldSaveException.Detail : "");
                    menuSave.Finished = true;
                    // Keep the weak terminal record, but not its live approval callback.
                }
            }
            if (checkpoint && (__exception != null || !__result)) _cargoCheckpointIterator = null;
            var busyOwner = __exception != null || !__result ? SaveBusyOwners.Retire(__instance) as SaveLoadManager : null;
            try
            {
                if (menuSave?.Cancelled == true || __exception is StaleMenuWorldSaveException)
                {
                    if (busyOwner != null) _saveBusy.SetValue(busyOwner, false);
                    __result = false;
                    return null; // Expected stale approval: retire only its iterator.
                }
                if (__exception != null)
                {
                    int slot = SaveSlots.currentSlot;
                    if (!checkpoint && (menuSave == null || menuSave.OwnsSlotRecovery(slot))) FailedSlots.Add(slot);
                    // A reused manager may already belong to a newer save iterator.
                    if (busyOwner != null) _saveBusy.SetValue(busyOwner, false);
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
                    int slot = SaveSlots.currentSlot;
                    if (menuSave == null || menuSave.OwnsSlotRecovery(slot)) FailedSlots.Remove(slot);
                }
            }
            catch (Exception e) { Plugin.Logger.LogError("[SavePatches] Save recovery failed: " + e); }
            finally { if (menuFinished) menuSave.ReleaseApproval(); }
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
