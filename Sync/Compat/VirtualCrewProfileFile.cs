using System;
using System.IO;
using System.Text;

namespace SailwindCoop.Sync
{
    // Unity-free storage of one Dedicated crew profile. A failed read must never look
    // like an empty profile: the next save would then erase the player's crew.
    internal static class VirtualCrewProfileFile
    {
        internal enum ReadResult { Missing, Loaded, Retry, Damaged }

        // Retry: a copy exists but cannot be opened now. An older backup is not used
        // then, because the newer file is probably fine. Damaged: both copies were
        // read and neither holds a profile.
        internal static ReadResult Read<T>(string path, Func<string, T> parse, out T profile, out bool recovered,
            out Exception error) where T : class
        {
            var primary = ReadOne(path, parse, out profile, out error);
            recovered = false;
            if (primary == ReadResult.Loaded || primary == ReadResult.Retry) return primary;

            var backup = ReadOne(path + ".bak", parse, out profile, out Exception backupError);
            recovered = backup == ReadResult.Loaded;
            error = error ?? backupError;
            return backup == ReadResult.Missing ? primary : backup;
        }

        private static ReadResult ReadOne<T>(string path, Func<string, T> parse, out T profile, out Exception error)
            where T : class
        {
            profile = null;
            error = null;
            string text;
            try { text = File.ReadAllText(path, Encoding.UTF8); }
            catch (Exception e) when (e is FileNotFoundException || e is DirectoryNotFoundException) { return ReadResult.Missing; }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { error = e; return ReadResult.Retry; }

            try
            {
                profile = string.IsNullOrWhiteSpace(text) ? null : parse(text);
                if (profile != null) return ReadResult.Loaded;
                error = new InvalidDataException("The crew profile is empty: " + path);
            }
            catch (Exception e) { error = e; }
            return ReadResult.Damaged;
        }

        internal static void SetAside(string path)
        {
            string suffix = ".damaged-" + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff");
            foreach (string copy in new[] { path, path + ".bak" })
                if (File.Exists(copy)) File.Move(copy, copy + suffix);
        }

        // preserveBackup: the file on disk is damaged, so keep the good backup.
        internal static void Write(string path, string json, bool preserveBackup)
        {
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            byte[] bytes = Encoding.UTF8.GetBytes(json);
            AtomicSaveFile.Write(path, s => s.Write(bytes, 0, bytes.Length), preserveBackup);
        }
    }
}
