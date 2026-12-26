using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace SailwindCoop.Runtime
{
    /// <summary>
    /// Allocates a persistent 0-based process slot among concurrent SailwindCoop copies
    /// on the same machine via non-shared OS lock files so multiple local test clients
    /// receive distinct cryptographic identities and personal character profiles.
    /// </summary>
    public static class LocalInstanceSlot
    {
        private const int MaxSlots = WorldServer.EmbeddedLocalProfilePaths.SlotCount;
        public const int MaxUiSlots = 16;

        public struct StartupOptions
        {
            public int? RequestedSlot;
            public string PlayerNameOverride;
            public bool FreshReset;
        }

        public sealed class Lease : IDisposable
        {
            private FileStream _stream;
            private bool _disposed;

            internal Lease(int slot, FileStream stream, string lockPath)
            {
                Slot = slot;
                _stream = stream;
                LockPath = lockPath;
            }

            public int Slot { get; }
            public string LockPath { get; }
            public bool HasLock => _stream != null;

#if EMBEDDED_OWNER_UNITY_QA
            internal event Action PrivateQaLeaseRetired;
            internal bool MatchesPrivateQaLockHandle(string expected) => EmbeddedUnityQaRegularHandle.Matches(_stream, expected);
#endif

            public void Dispose()
            {
                lock (Gate)
                {
                    if (_disposed) return;
                    _disposed = true;
                    try { _stream?.Dispose(); }
                    catch { }
                    _stream = null;
#if EMBEDDED_OWNER_UNITY_QA
                    var listeners = PrivateQaLeaseRetired;
                    PrivateQaLeaseRetired = null;
                    listeners?.Invoke();
#endif
                }
            }
        }

        // Keep selection, reset and release serialized with profile file operations.
        internal static readonly object Gate = new object();
        internal const string ProfileUnavailable = "Client profile unavailable. Select a free profile before joining.";
        private static Lease _processLease;
        private static OwnerKeyInitialization _ownerKeyInitialization;

        // A short in-process reservation around the explicit New file
        // commit. The existing OS slot lease remains held, without holding
        // Gate across filesystem work or allowing a slot reset/switch.
        internal sealed class OwnerKeyInitialization : IDisposable
        {
            private readonly Lease _slot;
            internal OwnerKeyInitialization(Lease slot) { _slot = slot; }

            internal bool IsCurrent()
            {
                lock (Gate) return ReferenceEquals(_ownerKeyInitialization, this) &&
                    ReferenceEquals(_processLease, _slot) && _slot.HasLock && !_activeResetRequiresRecovery;
            }

            public void Dispose()
            {
                lock (Gate)
                    if (ReferenceEquals(_ownerKeyInitialization, this)) _ownerKeyInitialization = null;
            }
        }

        internal static OwnerKeyInitialization TryBeginOwnerKeyInitialization(Lease selected)
        {
            lock (Gate)
            {
                if (_ownerKeyInitialization != null || selected?.HasLock != true ||
                    _activeResetRequiresRecovery || !ReferenceEquals(_processLease, selected)) return null;
                return _ownerKeyInitialization = new OwnerKeyInitialization(selected);
            }
        }

        private const string OwnerKeyInitializationBusy = "Wait for the local owner profile to finish preparing.";
        private static volatile bool _activeResetRequiresRecovery;
        internal static bool ActiveResetRequiresRecovery => _activeResetRequiresRecovery;

        // The owner does disk work outside Gate and compares this exact token afterwards.
        internal static Lease ReadActiveOwnerLease()
        {
            lock (Gate) return _processLease?.HasLock == true && !_activeResetRequiresRecovery ? _processLease : null;
        }

        internal static bool IsActiveOwnerLease(Lease lease)
        {
            lock (Gate)
                return lease?.HasLock == true && !_activeResetRequiresRecovery && ReferenceEquals(_processLease, lease);
        }

        internal static bool WithActiveLease(Func<int, bool> action)
        {
            lock (Gate)
                return _processLease?.HasLock == true && !_activeResetRequiresRecovery && action(_processLease.Slot);
        }

#if EMBEDDED_OWNER_UNITY_QA
        // A slot number alone does not prove ownership.
        // The opaque reference can be compared later but is never exported.
        internal static bool WithActivePrivateQaLease(Func<int, string, object, bool> observe)
        {
            lock (Gate)
            {
                var current = _processLease;
                return current?.HasLock == true && !_activeResetRequiresRecovery &&
                    observe(current.Slot, current.LockPath, current);
            }
        }
#endif

        /// <summary>Optional display name override supplied on the process command line (<c>-coop-name</c>).</summary>
        public static string StartupNameOverride { get; private set; }

        /// <summary>0-based slot, or the primary default before startup. Reading never claims a profile.</summary>
        public static int CurrentSlot
        {
            get
            {
                // Plugin.Awake selects the slot after parsing -coop-slot. An earlier read must
                // not preempt that choice or take a real lease in an offline assembly load.
                lock (Gate) return _processLease?.Slot ?? 0;
            }
        }

        public static string DefaultLockDirectory()
        {
#if ISOLATED_UNITY_QA
            return IsolatedUnityQa.RequireLockRoot();
#else
            string localAppData = null;
            try { localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData); }
            catch { }
            string baseDir = !string.IsNullOrWhiteSpace(localAppData) ? localAppData : Path.GetTempPath();
            return Path.Combine(baseDir, "SailwindCoop", "instances");
#endif
        }

        internal static bool IsValidSlot(int slot) => slot >= 0 && slot < MaxSlots;

        public static string FormatSlotFileName(string fileName, int slot) =>
            WorldServer.EmbeddedLocalProfilePaths.FormatSlotFileName(fileName, slot);

        public static StartupOptions ParseCommandLineArgs(string[] args)
        {
            var opts = new StartupOptions();
            if (args == null || args.Length == 0)
                return opts;

            for (int i = 0; i < args.Length; i++)
            {
                string arg = args[i];
                if (string.IsNullOrWhiteSpace(arg))
                    continue;

                if (string.Equals(arg, "-coop-slot", StringComparison.OrdinalIgnoreCase))
                {
                    if (i + 1 < args.Length && !IsCoopFlag(args[i + 1]))
                    {
                        i++;
                        if (int.TryParse(args[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int slotVal) &&
                            slotVal >= 0 && slotVal < MaxSlots)
                        {
                            opts.RequestedSlot = slotVal;
                        }
                    }
                }
                else if (string.Equals(arg, "-coop-client", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(arg, "-coop-profile", StringComparison.OrdinalIgnoreCase))
                {
                    if (i + 1 < args.Length && !IsCoopFlag(args[i + 1]))
                    {
                        i++;
                        if (int.TryParse(args[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int clientNum) &&
                            clientNum >= 1 && clientNum <= MaxSlots)
                        {
                            opts.RequestedSlot = clientNum - 1;
                        }
                    }
                }
                else if (string.Equals(arg, "-coop-name", StringComparison.OrdinalIgnoreCase))
                {
                    if (i + 1 < args.Length && !IsCoopFlag(args[i + 1]))
                    {
                        i++;
                        string clean = SanitizeSlotName(args[i], null);
                        if (!string.IsNullOrWhiteSpace(clean))
                            opts.PlayerNameOverride = clean;
                    }
                }
                else if (string.Equals(arg, "-coop-fresh", StringComparison.OrdinalIgnoreCase))
                {
                    opts.FreshReset = true;
                }
            }

            return opts;
        }

        private static bool IsCoopFlag(string value)
            => !string.IsNullOrEmpty(value) && value.StartsWith("-coop-", StringComparison.OrdinalIgnoreCase);

        public static int InitializeFromCommandLine(
            string[] args,
            string lockDirectory,
            string configSubDir,
            string persistentDataDir,
            Action<string> log = null)
        {
            lock (Gate)
            {
                if (_processLease?.HasLock == true)
                    return _processLease.Slot;

                StartupOptions opts = ParseCommandLineArgs(args);
                string resolvedLockDir = string.IsNullOrWhiteSpace(lockDirectory) ? DefaultLockDirectory() : lockDirectory;

                if (opts.RequestedSlot.HasValue)
                {
                    if (TryAcquireSpecificInDirectory(resolvedLockDir, opts.RequestedSlot.Value, out Lease requestedLease, out string acquireError))
                    {
                        _processLease = requestedLease;
                    }
                    else
                    {
                        if (SlotCharacterReset.HasPendingMarker(Path.Combine(resolvedLockDir, "slot-" + opts.RequestedSlot.Value + ".lock")))
                            throw new InvalidOperationException(acquireError + " Recover it before opening this profile.");
                        _processLease = AcquireInDirectory(resolvedLockDir);
                        log?.Invoke("[LocalInstanceSlot] " + acquireError + " Assigned slot #" + (_processLease.Slot + 1) + ".");
                    }
                }
                else
                {
                    _processLease = AcquireInDirectory(resolvedLockDir);
                }

                int slot = _processLease.Slot;
                bool hasLock = _processLease.HasLock;
                bool slotMatchesRequest = !opts.RequestedSlot.HasValue || (opts.RequestedSlot.Value == slot && hasLock);
                StartupNameOverride = !string.IsNullOrWhiteSpace(opts.PlayerNameOverride)
                    ? opts.PlayerNameOverride
                    : null;

                string assignedLock = Path.Combine(resolvedLockDir, "slot-" + slot + ".lock");
                if (!hasLock && SlotCharacterReset.HasPendingMarker(assignedLock))
                    throw new InvalidOperationException("The selected co-op profile has an unfinished reset; not loading a replacement identity: " +
                        SlotCharacterReset.MarkerPath(assignedLock));

                if (!hasLock)
                {
                    log?.Invoke("[LocalInstanceSlot] WARNING: Could not acquire instance lock file in '" +
                                resolvedLockDir + "'. " + ProfileUnavailable);
                    return slot;
                }

                if (opts.RequestedSlot.HasValue && !slotMatchesRequest)
                {
                    log?.Invoke("[LocalInstanceSlot] Requested slot #" + (opts.RequestedSlot.Value + 1) +
                                " could not be acquired; keeping fallback slot #" + (slot + 1) +
                                " (skipping -coop-fresh and persistent -coop-name write).");
                    return slot;
                }

                if (!string.IsNullOrWhiteSpace(StartupNameOverride) && slot > 0 && hasLock)
                    WriteSlotPlayerName(configSubDir, slot, StartupNameOverride);

                bool requestedZeroMatched = opts.RequestedSlot.HasValue && opts.RequestedSlot.Value == 0 && slot == 0;
                if (opts.FreshReset && hasLock && (slot > 0 || requestedZeroMatched))
                {
                    if (TryResetActiveSlotCharacterFiles(configSubDir, persistentDataDir, out int archived, out string resetError))
                        log?.Invoke("[LocalInstanceSlot] Fresh client reset on slot #" + (slot + 1) +
                                    ": archived " + archived + " character file(s).");
                    else
                    {
                        _processLease.Dispose();
                        _processLease = null;
                        throw new InvalidOperationException("-coop-fresh did not complete; the selected profile was not loaded. " + resetError);
                    }
                }

                return slot;
            }
        }

        public static Lease AcquireInDirectory(string directory)
        {
            if (string.IsNullOrWhiteSpace(directory))
                return new Lease(0, null, "");

            try
            {
                Directory.CreateDirectory(directory);
                for (int slot = 0; slot < MaxSlots; slot++)
                {
                    if (TryAcquireSpecificInDirectory(directory, slot, out Lease lease, out _))
                        return lease;
                }
            }
            catch
            {
                // Fall back to slot 0 if lock directory cannot be created.
            }

            return new Lease(0, null, "");
        }

        public static bool TryAcquireSpecificInDirectory(string directory, int targetSlot, out Lease lease, out string error)
        {
            lease = null;
            if (targetSlot < 0 || targetSlot >= MaxSlots)
            {
                error = "Client slot out of range.";
                return false;
            }
            if (string.IsNullOrWhiteSpace(directory))
            {
                error = "Lock directory is unavailable.";
                return false;
            }

            string lockPath = Path.Combine(directory, "slot-" + targetSlot + ".lock");
            try
            {
                Directory.CreateDirectory(directory);
                var fs = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                if (SlotCharacterReset.HasPendingMarker(lockPath))
                {
                    fs.Dispose();
                    error = "Client #" + (targetSlot + 1) + " has an unfinished profile reset: " +
                        SlotCharacterReset.MarkerPath(lockPath);
                    return false;
                }
                lease = new Lease(targetSlot, fs, lockPath);
                error = "";
                return true;
            }
            catch (IOException)
            {
                error = "Client #" + (targetSlot + 1) + " is open in another game window.";
                return false;
            }
            catch (UnauthorizedAccessException)
            {
                error = "Client #" + (targetSlot + 1) + " lock is inaccessible.";
                return false;
            }
            catch (Exception ex)
            {
                error = "Could not lock Client #" + (targetSlot + 1) + ": " + ex.Message;
                return false;
            }
        }

        public static bool TrySwitchSlotInDirectory(string directory, int targetSlot, ref Lease currentLease, out string error)
        {
            if (targetSlot < 0 || targetSlot >= MaxSlots)
            {
                error = "Client slot out of range.";
                return false;
            }
            if (currentLease != null && currentLease.Slot == targetSlot && currentLease.HasLock)
            {
                error = "";
                return true;
            }

            if (!TryAcquireSpecificInDirectory(directory, targetSlot, out Lease nextLease, out error))
                return false;

            Lease previous = currentLease;
            currentLease = nextLease;
            previous?.Dispose();
            error = "";
            return true;
        }

        public static bool TrySwitchSlot(int targetSlot, out string error)
        {
            lock (Gate)
            {
                if (_ownerKeyInitialization != null) { error = OwnerKeyInitializationBusy; return false; }
                string dir = DefaultLockDirectory();
                if (_activeResetRequiresRecovery)
                {
                    error = "Finish recovering the interrupted profile reset before selecting another client.";
                    return false;
                }
                if (_processLease == null)
                    _processLease = AcquireInDirectory(dir);
                return TrySwitchSlotInDirectory(dir, targetSlot, ref _processLease, out error);
            }
        }

        public static bool TryCycleSlotInDirectory(
            string directory,
            int delta,
            int maxSlots,
            ref Lease currentLease,
            out int newSlot,
            out string error)
        {
            int count = Math.Min(MaxSlots, Math.Max(1, maxSlots));
            int startSlot = currentLease != null ? currentLease.Slot : 0;
            int step = delta >= 0 ? 1 : -1;

            for (int offset = 1; offset <= count; offset++)
            {
                int candidate = ((startSlot + step * offset) % count + count) % count;
                if (candidate == startSlot && currentLease?.HasLock == true)
                    continue;
                if (TrySwitchSlotInDirectory(directory, candidate, ref currentLease, out _))
                {
                    newSlot = candidate;
                    error = "";
                    return true;
                }
            }

            newSlot = startSlot;
            error = "No other free client profile slots available.";
            return false;
        }

        public static bool TryCycleSlot(int delta, out int newSlot, out string error)
        {
            lock (Gate)
            {
                if (_ownerKeyInitialization != null)
                {
                    newSlot = _processLease.Slot;
                    error = OwnerKeyInitializationBusy;
                    return false;
                }
                string dir = DefaultLockDirectory();
                if (_processLease == null)
                    _processLease = AcquireInDirectory(dir);
                if (_activeResetRequiresRecovery)
                {
                    newSlot = _processLease.Slot;
                    error = "Finish recovering the interrupted profile reset before selecting another client.";
                    return false;
                }
                return TryCycleSlotInDirectory(dir, delta, MaxUiSlots, ref _processLease, out newSlot, out error);
            }
        }

        public static bool TrySwitchToFreshSlotInDirectory(
            string lockDirectory,
            string configSubDir,
            string persistentDataDir,
            int maxSlots,
            ref Lease currentLease,
            out int freshSlot,
            out bool resetReusedSlot,
            out string error)
        {
            int count = Math.Min(MaxSlots, Math.Max(2, maxSlots));
            int currentSlot = currentLease != null ? currentLease.Slot : 0;

            // "New Client" is not consent to erase another character (or this one).
            // Verify emptiness while holding the candidate's lease, before giving up our own.
            resetReusedSlot = false; // Retain the public signature used by existing callers.
            for (int candidate = 1; candidate < count; candidate++)
            {
                bool alreadyHeld = currentLease != null && currentLease.Slot == candidate && currentLease.HasLock;
                Lease next = null;
                if (!alreadyHeld && !TryAcquireSpecificInDirectory(lockDirectory, candidate, out next, out _))
                    continue;
                if (SlotHasSavedCharacter(configSubDir, persistentDataDir, candidate))
                {
                    next?.Dispose();
                    continue;
                }
                if (!alreadyHeld)
                {
                    Lease previous = currentLease;
                    currentLease = next;
                    previous?.Dispose();
                }
                freshSlot = candidate;
                error = "";
                return true;
            }

            freshSlot = currentSlot;
            error = "No empty client profile slot is available. To erase a character, select it and confirm Reset Start.";
            return false;
        }

        public static bool TrySwitchToFreshSlot(
            string configSubDir,
            string persistentDataDir,
            out int freshSlot,
            out bool resetReusedSlot,
            out string error)
        {
            lock (Gate)
            {
                if (_ownerKeyInitialization != null)
                {
                    freshSlot = _processLease.Slot;
                    resetReusedSlot = false;
                    error = OwnerKeyInitializationBusy;
                    return false;
                }
                string dir = DefaultLockDirectory();
                if (_processLease == null)
                    _processLease = AcquireInDirectory(dir);
                if (_activeResetRequiresRecovery)
                {
                    freshSlot = _processLease.Slot;
                    resetReusedSlot = false;
                    error = "Finish recovering the interrupted profile reset before selecting another client.";
                    return false;
                }
                return TrySwitchToFreshSlotInDirectory(
                    dir,
                    configSubDir,
                    persistentDataDir,
                    MaxUiSlots,
                    ref _processLease,
                    out freshSlot,
                    out resetReusedSlot,
                    out error);
            }
        }

        public static string DefaultPlayerNameForSlot(int slot)
            => slot <= 0 ? "Player" : ("Sailor " + (slot + 1));

        public static string ReadSlotPlayerName(string configSubDir, int slot, string slot0Fallback = "Player")
        {
            if (slot <= 0)
                return SanitizeSlotName(slot0Fallback, "Player");

            string fallback = DefaultPlayerNameForSlot(slot);
            if (string.IsNullOrWhiteSpace(configSubDir))
                return fallback;

            try
            {
                string path = Path.Combine(configSubDir, FormatSlotFileName("player-name.txt", slot));
                if (!File.Exists(path))
                    return fallback;
                string raw = File.ReadAllText(path, Encoding.UTF8);
                return SanitizeSlotName(raw, fallback);
            }
            catch
            {
                return fallback;
            }
        }

        public static void WriteSlotPlayerName(string configSubDir, int slot, string playerName)
        {
            if (slot <= 0 || string.IsNullOrWhiteSpace(configSubDir))
                return;

            string clean = SanitizeSlotName(playerName, DefaultPlayerNameForSlot(slot));
            string path = Path.Combine(configSubDir, FormatSlotFileName("player-name.txt", slot));
            string temp = path + ".tmp";
            try
            {
                Directory.CreateDirectory(configSubDir);
                File.WriteAllText(temp, clean, new UTF8Encoding(false));
                if (File.Exists(path))
                    File.Replace(temp, path, destinationBackupFileName: null, ignoreMetadataErrors: true);
                else
                    File.Move(temp, path);
            }
            catch
            {
                try { if (File.Exists(temp)) File.Delete(temp); }
                catch { }
            }
        }

        public static bool SlotHasSavedCharacter(string configSubDir, string persistentDataDir, int slot)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(configSubDir))
                {
                    string keyPath = Path.Combine(configSubDir, FormatSlotFileName("coop_identity.key", slot));
                    string classicId = Path.Combine(configSubDir, FormatSlotFileName("player-identity.txt", slot));
                    if (File.Exists(keyPath) || File.Exists(keyPath + ".bak") ||
                        File.Exists(classicId) || File.Exists(classicId + ".bak"))
                        return true;
                }
                if (!string.IsNullOrWhiteSpace(persistentDataDir))
                {
                    string profilePath = Path.Combine(persistentDataDir, FormatSlotFileName("coop_profile.dat", slot));
                    if (File.Exists(profilePath) || File.Exists(profilePath + ".bak"))
                        return true;
                }
            }
            catch
            {
            }
            return false;
        }

        internal static bool TryResetActiveSlotCharacterFiles(string configSubDir, string persistentDataDir, out int archived, out string error)
        {
            lock (Gate)
            {
                if (_ownerKeyInitialization != null)
                {
                    archived = 0;
                    error = OwnerKeyInitializationBusy;
                    return false;
                }
                if (_activeResetRequiresRecovery)
                {
                    archived = 0;
                    error = "An interrupted profile reset must be recovered first.";
                    return false;
                }
                bool success = SlotCharacterReset.TryArchive(_processLease, configSubDir, persistentDataDir,
                    out archived, out bool needsRecovery, out error);
                _activeResetRequiresRecovery = needsRecovery;
                return success;
            }
        }

        // Compatibility entry point; no longer claims success for a partial reset and never erases an unowned slot.
        public static int ResetSlotCharacterFiles(string configSubDir, string persistentDataDir, int slot)
        {
            lock (Gate)
            {
                if (_processLease == null || _processLease.Slot != slot)
                    throw new InvalidOperationException("Reset requires the selected client slot's lease.");
                if (!TryResetActiveSlotCharacterFiles(configSubDir, persistentDataDir, out int archived, out string error))
                    throw new IOException(error);
                return archived;
            }
        }
        private static string SanitizeSlotName(string raw, string fallback)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return fallback;

            var sb = new StringBuilder(Math.Min(raw.Length, 32));
            for (int i = 0; i < raw.Length; i++)
            {
                char c = raw[i];
                if (char.IsControl(c))
                    continue;
                if (sb.Length == 0 && char.IsWhiteSpace(c))
                    continue;
                sb.Append(c);
                if (sb.Length >= 32)
                    break;
            }
            string clean = sb.ToString().Trim();
            return clean.Length == 0 ? fallback : clean;
        }
    }
}
