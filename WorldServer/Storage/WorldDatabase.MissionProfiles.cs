using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldDatabase
    {
        private const string LegacyAcceptFloor = "mission-accept-fence:v1:";
        private const string LegacyPreparedHistory = "mission-history:v1:";

        private static void WritePrivateMissionState(BinaryWriter writer, PlayerRecord profile)
        {
            byte flags = (byte)((profile.CanonicalAcceptRevision.HasValue ? 1 : 0) |
                (profile.PreparedFreightHistory != null ? 2 : 0));
            writer.Write(flags);
            if ((flags & 1) != 0) writer.Write(profile.CanonicalAcceptRevision.Value);
            if ((flags & 2) != 0)
            {
                writer.Write(profile.PreparedFreightHistory.Length);
                writer.Write(profile.PreparedFreightHistory);
            }
        }

        private static void ReadPrivateMissionState(BinaryReader reader, PlayerRecord profile)
        {
            byte flags = reader.ReadByte();
            if ((flags & ~3) != 0) throw new InvalidDataException("Unknown private mission profile data.");
            if ((flags & 1) != 0) profile.CanonicalAcceptRevision = reader.ReadUInt32();
            if ((flags & 2) != 0)
            {
                var history = ReadCheckedBytes(reader, PreparedMissionBook.MaxBytes);
                PreparedMissionBook.Decode(history);
                profile.PreparedFreightHistory = history;
            }
        }

        // Old checkpoints stored one or two files per actor. Import AFTER profiles
        // and both authenticated sidecar sources have loaded. Purged players do not
        // reappear. The next checkpoint writes only PRO6 fields, not copies of keys.
        internal void ImportLegacyMissionProfiles()
        {
            var retired = new List<string>();
            foreach (var kv in Sidecars)
            {
                bool fence = kv.Key.StartsWith(LegacyAcceptFloor, StringComparison.Ordinal);
                if (!fence && !kv.Key.StartsWith(LegacyPreparedHistory, StringComparison.Ordinal)) continue;
                if (!Guid.TryParseExact(kv.Key.Substring(fence ? LegacyAcceptFloor.Length : LegacyPreparedHistory.Length),
                    "N", out var actor)) continue;
                retired.Add(kv.Key);
                if (!Players.TryGetValue(actor, out var profile)) continue;
                if (fence)
                {
                    if (kv.Value == null || kv.Value.Length != sizeof(uint))
                        throw new InvalidDataException("Invalid legacy canonical mission revision.");
                    using var reader = new BinaryReader(new MemoryStream(kv.Value, false));
                    uint revision = reader.ReadUInt32();
                    if (profile.CanonicalAcceptRevision.HasValue && profile.CanonicalAcceptRevision.Value != revision)
                        throw new InvalidDataException("Conflicting canonical mission revisions.");
                    profile.CanonicalAcceptRevision = revision;
                }
                else
                {
                    PreparedMissionBook.Decode(kv.Value);
                    if (profile.PreparedFreightHistory != null && !profile.PreparedFreightHistory.SequenceEqual(kv.Value))
                        throw new InvalidDataException("Conflicting prepared mission histories.");
                    profile.PreparedFreightHistory = kv.Value;
                }
            }
            foreach (string key in retired) Sidecars.Remove(key);
        }
    }
}
