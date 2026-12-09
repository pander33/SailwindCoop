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
        private const int MaxSlots = 64;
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

            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                try { _stream?.Dispose(); }
                catch { }
                _stream = null;
            }
        }

        private static readonly object Gate = new object();
        private static Lease _processLease;

        /// <summary>Optional display name override supplied on the process command line (<c>-coop-name</c>).</summary>
        public static string StartupNameOverride { get; private set; }

        /// <summary>0-based slot for the current process (0 = primary instance).</summary>
        public static int CurrentSlot
        {
            get
            {
                lock (Gate)
                {
                    if (_processLease == null)
                        _processLease = AcquireInDirectory(DefaultLockDirectory());
                    return _processLease.Slot;
                }
            }
        }

        public static string DefaultLockDirectory()
        {
            string localAppData = null;
            try { localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData); }
            catch { }
            string baseDir = !string.IsNullOrWhiteSpace(localAppData) ? localAppData : Path.GetTempPath();
            return Path.Combine(baseDir, "SailwindCoop", "instances");
        }

        public static string FormatSlotFileName(string fileName, int slot)
        {
            if (slot <= 0 || string.IsNullOrEmpty(fileName)) return fileName;
            string dir = Path.GetDirectoryName(fileName);
            string stem = Path.GetFileNameWithoutExtension(fileName);
            string ext = Path.GetExtension(fileName);
            string formatted = stem + "." + slot + ext;
            return string.IsNullOrEmpty(dir) ? formatted : Path.Combine(dir, formatted);
        }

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
                if (_processLease != null)
                    return _processLease.Slot;

                StartupOptions opts = ParseCommandLineArgs(args);
                string resolvedLockDir = string.IsNullOrWhiteSpace(lockDirectory) ? DefaultLockDirectory() : lockDirectory;

                if (opts.RequestedSlot.HasValue)
                {
                    if (TryAcquireSpecificInDirectory(resolvedLockDir, opts.RequestedSlot.Value, out Lease requestedLease, out _))
                    {
                        _processLease = requestedLease;
                    }
                    else
                    {
                        _processLease = AcquireInDirectory(resolvedLockDir);
                        log?.Invoke("[LocalInstanceSlot] Requested slot #" + (opts.RequestedSlot.Value + 1) +
                                    " is in use; assigned slot #" + (_processLease.Slot + 1) + ".");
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

                if (!hasLock)
                {
                    log?.Invoke("[LocalInstanceSlot] WARNING: Could not acquire instance lock file in '" +
                                resolvedLockDir + "'; running unlocked on slot #1.");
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
                    int removed = ResetSlotCharacterFiles(configSubDir, persistentDataDir, slot);
                    log?.Invoke("[LocalInstanceSlot] Fresh client reset on slot #" + (slot + 1) +
                                ": removed " + removed + " character file(s).");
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
                string dir = DefaultLockDirectory();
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
                if (candidate == startSlot)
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
                string dir = DefaultLockDirectory();
                if (_processLease == null)
                    _processLease = AcquireInDirectory(dir);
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

            for (int candidate = 1; candidate < count; candidate++)
            {
                if (SlotHasSavedCharacter(configSubDir, persistentDataDir, candidate))
                    continue;

                if (currentLease != null && currentLease.Slot == candidate && currentLease.HasLock)
                {
                    freshSlot = candidate;
                    resetReusedSlot = false;
                    error = "";
                    return true;
                }

                if (TrySwitchSlotInDirectory(lockDirectory, candidate, ref currentLease, out _))
                {
                    freshSlot = candidate;
                    resetReusedSlot = false;
                    error = "";
                    return true;
                }
            }

            for (int pass = 0; pass < 2; pass++)
            {
                for (int candidate = 1; candidate < count; candidate++)
                {
                    if (pass == 0 && candidate == currentSlot)
                        continue;

                    bool switched = (currentLease != null && currentLease.Slot == candidate && currentLease.HasLock) ||
                                    TrySwitchSlotInDirectory(lockDirectory, candidate, ref currentLease, out _);
                    if (!switched)
                        continue;

                    ResetSlotCharacterFiles(configSubDir, persistentDataDir, candidate);
                    freshSlot = candidate;
                    resetReusedSlot = true;
                    error = "";
                    return true;
                }
            }

            freshSlot = currentSlot;
            resetReusedSlot = false;
            error = "All client profile slots (2-" + count + ") are open in other windows.";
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
                string dir = DefaultLockDirectory();
                if (_processLease == null)
                    _processLease = AcquireInDirectory(dir);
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
                    if (File.Exists(keyPath) || File.Exists(keyPath + ".bak"))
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

        public static int ResetSlotCharacterFiles(string configSubDir, string persistentDataDir, int slot)
        {
            if (slot < 0 || slot >= MaxSlots)
                return 0;

            int removed = 0;

            if (!string.IsNullOrWhiteSpace(configSubDir) && Directory.Exists(configSubDir))
            {
                string identityKey = Path.Combine(configSubDir, FormatSlotFileName("coop_identity.key", slot));
                removed += DeleteWithBackups(identityKey);

                string legacyIdentity = Path.Combine(configSubDir, FormatSlotFileName("player-identity.txt", slot));
                removed += DeleteWithBackups(legacyIdentity);
            }

            if (!string.IsNullOrWhiteSpace(persistentDataDir) && Directory.Exists(persistentDataDir))
            {
                string profilePath = Path.Combine(persistentDataDir, FormatSlotFileName("coop_profile.dat", slot));
                removed += DeleteWithBackups(profilePath);

                string slotSaveName = FormatSlotFileName("slot6.save", slot);
                string slotSavePath = Path.Combine(persistentDataDir, slotSaveName);
                removed += DeleteWithBackups(slotSavePath);

                for (int backupIndex = 1; backupIndex <= 5; backupIndex++)
                {
                    string backupName = FormatSlotFileName("slot6_backup" + backupIndex + ".save", slot);
                    removed += DeleteWithBackups(Path.Combine(persistentDataDir, backupName));
                }

                try
                {
                    string prefixCoopsave = slotSaveName + ".coopsave-";
                    string prefixJoin = slotSaveName + ".";
                    foreach (string candidate in Directory.EnumerateFiles(persistentDataDir, slotSaveName + ".*"))
                    {
                        string fileName = Path.GetFileName(candidate);
                        if (string.IsNullOrEmpty(fileName))
                            continue;
                        if (fileName.StartsWith(prefixCoopsave, StringComparison.OrdinalIgnoreCase) ||
                            (fileName.StartsWith(prefixJoin, StringComparison.OrdinalIgnoreCase) &&
                             fileName.EndsWith(".join", StringComparison.OrdinalIgnoreCase)))
                        {
                            removed += DeleteIfExists(candidate);
                        }
                    }
                }
                catch
                {
                }
            }

            return removed;
        }

        private static int DeleteWithBackups(string basePath)
        {
            int count = 0;
            count += DeleteIfExists(basePath);
            count += DeleteIfExists(basePath + ".bak");
            count += DeleteIfExists(basePath + ".tmp");

            try
            {
                string dir = Path.GetDirectoryName(basePath);
                string fileName = Path.GetFileName(basePath);
                if (!string.IsNullOrEmpty(dir) && !string.IsNullOrEmpty(fileName) && Directory.Exists(dir))
                {
                    foreach (string tempFile in Directory.EnumerateFiles(dir, fileName + ".*.tmp"))
                        count += DeleteIfExists(tempFile);
                }
            }
            catch
            {
            }

            return count;
        }

        private static int DeleteIfExists(string path)
        {
            if (string.IsNullOrEmpty(path))
                return 0;
            try
            {
                if (!File.Exists(path))
                    return 0;
                File.Delete(path);
                return 1;
            }
            catch
            {
                return 0;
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
