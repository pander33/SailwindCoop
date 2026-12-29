using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.Serialization.Formatters.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using SailwindCoop.Sync;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Runtime
{
    // What only the owner's own game knows (journal, receipts, known prices, quests, chart marks) is written to the
    // slot at Save and stop. This copy beside the slot link keeps it when the game closes before that.
    internal static class OwnerPersonalJournal
    {
        private const int MaxPayloadBytes = 64 * 1024 * 1024;
        private static readonly byte[] Tag = Encoding.ASCII.GetBytes("SWOJ1");

        private static string Leaf(int slot, int profile, Guid world) =>
            string.Format(CultureInfo.InvariantCulture, "slot{0}-p{1}.{2:N}.personal", slot, profile, world);

        internal static string PathFor(string configRoot, int slot, int profile, Guid world)
        {
            if (slot < 1 || slot > 6 || profile < 0 || profile >= EmbeddedLocalProfilePaths.SlotCount || world == Guid.Empty)
                throw new ArgumentException("Missing hosted journal scope.");
            return Path.Combine(configRoot, "SailwindCoop", "host-links", Leaf(slot, profile, world));
        }

        // SWOJ1 has the world GUID in its checked header. Its slot and profile
        // are the canonical path selected by the already verified hosted slot link.
        // Never search other paths or infer a selected scope from backup contents.
        private static bool IsCanonicalPath(string path, Guid world)
        {
            if (string.IsNullOrEmpty(path) || world == Guid.Empty) return false;
            string leaf = Path.GetFileName(path);
            string suffix = "." + world.ToString("N") + ".personal";
            if (!leaf.StartsWith("slot", StringComparison.Ordinal) || !leaf.EndsWith(suffix, StringComparison.Ordinal))
                return false;
            string scope = leaf.Substring(4, leaf.Length - 4 - suffix.Length);
            string[] parts = scope.Split(new[] { "-p" }, StringSplitOptions.None);
            if (parts.Length != 2 || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int slot) ||
                !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int profile) ||
                slot < 1 || slot > 6 || profile < 0 || profile >= EmbeddedLocalProfilePaths.SlotCount || leaf != Leaf(slot, profile, world))
                return false;
            string parent = Path.GetDirectoryName(path);
            return Path.GetFileName(parent) == "host-links" && Path.GetFileName(Path.GetDirectoryName(parent)) == "SailwindCoop";
        }

        internal static void Write(string path, Guid world, SaveContainer personalFieldsOnly) =>
            WriteBytes(path, world, Pack(world, personalFieldsOnly));

        internal static byte[] Pack(Guid world, SaveContainer personalFieldsOnly)
        {
            if (world == Guid.Empty || personalFieldsOnly == null) throw new ArgumentException("Missing hosted world or personal data.");
            using (var payload = new MemoryStream())
            using (var output = new MemoryStream())
            using (var writer = new BinaryWriter(output))
            using (var sha = SHA256.Create())
            {
                new BinaryFormatter().Serialize(payload, personalFieldsOnly);
                if (payload.Length <= 0 || payload.Length > MaxPayloadBytes) throw new InvalidDataException("Owner journal exceeds its storage limit.");
                writer.Write(Tag);
                writer.Write(world.ToByteArray());
                writer.Write(checked((int)payload.Length));
                writer.Write(payload.GetBuffer(), 0, (int)payload.Length);
                writer.Flush();
                writer.Write(sha.ComputeHash(output.GetBuffer(), 0, (int)output.Length));
                writer.Flush();
                return output.ToArray();
            }
        }

        internal static void WriteBytes(string path, Guid world, byte[] packed)
        {
            if (!IsCanonicalPath(path, world)) throw new InvalidDataException("Invalid owner journal scope.");
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            // A recovered backup may be the only good previous cut. Replacing a
            // damaged primary must not rotate those bad bytes over it.
            bool preserveBackup = ReadOne(path, world) == null;
            AtomicSaveFile.Write(path, stream => stream.Write(packed, 0, packed.Length), preserveBackup);
        }

        // Null: neither the primary nor the verified previous cut belongs to
        // this selected world. Only then fall back to the slot's own data.
        internal static SaveContainer TryRead(string path, Guid world)
        {
            if (!IsCanonicalPath(path, world)) return null;
            return ReadOne(path, world) ?? ReadOne(path + ".bak", world);
        }

        private static SaveContainer ReadOne(string path, Guid world)
        {
            try
            {
                if (!File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return null;
                int header = Tag.Length + 16 + 4;
                byte[] bytes;
                using (var file = File.OpenRead(path))
                {
                    if (file.Length < header + 32 || file.Length > header + MaxPayloadBytes + 32L) return null;
                    using (var reader = new BinaryReader(file, Encoding.UTF8, leaveOpen: true))
                        bytes = reader.ReadBytes((int)file.Length);
                }
                if (bytes.Length < header + 32 || !bytes.Take(Tag.Length).SequenceEqual(Tag)) return null;
                int length = BitConverter.ToInt32(bytes, Tag.Length + 16);
                if (length <= 0 || length > MaxPayloadBytes || bytes.Length != header + length + 32 ||
                    new Guid(bytes.Skip(Tag.Length).Take(16).ToArray()) != world) return null;
                // Our own file is read like the slot beside it: only after its checksum matched.
                using (var sha = SHA256.Create())
                    if (!sha.ComputeHash(bytes, 0, header + length).SequenceEqual(bytes.Skip(header + length))) return null;
                using (var payload = new MemoryStream(bytes, header, length, false))
                    return new BinaryFormatter().Deserialize(payload) as SaveContainer;
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[Hosted slot] Could not read the owner's saved journal: " + e.Message);
                return null;
            }
        }

        internal static void Delete(string path, Guid world)
        {
            if (!IsCanonicalPath(path, world)) throw new InvalidDataException("Invalid owner journal scope.");
            // The slot already holds this progress. Delete the older cut first:
            // if a refusal interrupts cleanup, the latest primary still exists.
            File.Delete(path + ".bak");
            File.Delete(path);
        }

        // The personal data for continuing a hosted world. A field the journal does not have comes from the slot.
        internal static SaveContainer ForContinue(SaveContainer journal, SaveContainer slot)
        {
            if (journal == null) return slot;
            if (slot == null) return journal;
            journal.loggedMissions = journal.loggedMissions ?? slot.loggedMissions;
            journal.tradeReceipts = journal.tradeReceipts ?? slot.tradeReceipts;
            journal.quests = journal.quests ?? slot.quests;
            journal.playerKnownPrices = journal.playerKnownPrices ?? slot.playerKnownPrices;
            journal.currencyDayLogs = journal.currencyDayLogs ?? slot.currencyDayLogs;
            journal.dayLogs = journal.dayLogs ?? slot.dayLogs;
            journal.savedPrefabs = journal.savedPrefabs ?? slot.savedPrefabs;
            return journal;
        }
    }

    // One per hosted session with a slot. Offer runs on the main thread, writing on a worker.
    internal sealed class OwnerPersonalRecorder
    {
        internal const float IntervalSeconds = 60f;
        private readonly string _path;
        private readonly Guid _world;
        private readonly object _gate = new object();
        private byte[] _written;
        private long _offered, _done;
        private bool _closed;
        internal float NextAt;

        internal OwnerPersonalRecorder(string path, Guid world) { _path = path; _world = world; }

        internal void Offer(SaveContainer personal, bool now)
        {
            if (personal == null) return;
            byte[] packed = OwnerPersonalJournal.Pack(_world, personal);
            long number = Interlocked.Increment(ref _offered);
            if (now) Store(packed, number);
            else ThreadPool.QueueUserWorkItem(_ => Store(packed, number));
        }

        private void Store(byte[] packed, long number)
        {
            try
            {
                lock (_gate)
                {
                    if (_closed || number <= _done) return;
                    _done = number;
                    if (_written != null && _written.SequenceEqual(packed)) return;
                    OwnerPersonalJournal.WriteBytes(_path, _world, packed);
                    _written = packed;
                }
            }
            catch (Exception e) { Plugin.Logger?.LogWarning("[Hosted slot] Could not write the owner's journal: " + e.Message); }
        }

        // The slot now holds everything. A write that is still queued must not bring the file back.
        internal void Delete()
        {
            lock (_gate)
            {
                _closed = true;
                OwnerPersonalJournal.Delete(_path, _world);
            }
        }
    }
}
