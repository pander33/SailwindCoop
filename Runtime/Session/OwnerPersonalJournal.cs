using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.Serialization.Formatters.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using SailwindCoop.Sync;

namespace SailwindCoop.Runtime
{
    // What only the owner's own game knows (journal, receipts, known prices, quests, chart marks) is written to the
    // slot at Save and stop. This copy beside the slot link keeps it when the game closes before that.
    internal static class OwnerPersonalJournal
    {
        private const int MaxPayloadBytes = 64 * 1024 * 1024;
        private static readonly byte[] Tag = Encoding.ASCII.GetBytes("SWOJ1");

        internal static string PathFor(string configRoot, int slot, int profile, Guid world) =>
            Path.Combine(configRoot, "SailwindCoop", "host-links",
                string.Format(CultureInfo.InvariantCulture, "slot{0}-p{1}.{2:N}.personal", slot, profile, world));

        internal static void Write(string path, Guid world, SaveContainer personalFieldsOnly) =>
            WriteBytes(path, Pack(world, personalFieldsOnly));

        internal static byte[] Pack(Guid world, SaveContainer personalFieldsOnly)
        {
            if (world == Guid.Empty || personalFieldsOnly == null) throw new ArgumentException("Missing hosted world or personal data.");
            using (var payload = new MemoryStream())
            using (var output = new MemoryStream())
            using (var writer = new BinaryWriter(output))
            using (var sha = SHA256.Create())
            {
                new BinaryFormatter().Serialize(payload, personalFieldsOnly);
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

        internal static void WriteBytes(string path, byte[] packed)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            AtomicSaveFile.Write(path, stream => stream.Write(packed, 0, packed.Length));
        }

        // Null: missing, torn, changed or of another world. The slot's own data is used then.
        internal static SaveContainer TryRead(string path, Guid world)
        {
            try
            {
                if (!File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return null;
                byte[] bytes = File.ReadAllBytes(path);
                int header = Tag.Length + 16 + 4;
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
                    OwnerPersonalJournal.WriteBytes(_path, packed);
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
                File.Delete(_path);
            }
        }
    }
}
