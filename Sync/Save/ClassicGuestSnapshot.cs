using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Serialization.Formatters.Binary;

namespace SailwindCoop.Sync
{
    internal static class ClassicGuestSnapshot
    {
        internal static byte[] Sanitize(byte[] data, string tokenKey, Guid liveSession)
        {
            if (data == null || data.Length == 0) throw new InvalidDataException("Guest snapshot is empty.");
            var formatter = new BinaryFormatter();
            SaveContainer world;
            using (var stream = new MemoryStream(data, writable: false))
                world = formatter.Deserialize(stream) as SaveContainer;
            if (world == null) throw new InvalidDataException("Invalid guest snapshot container.");

            bool changed = ClassicEconomyReputation.StripFromGuestSnapshot(world.modData);
            changed |= ClassicCarrierJournal.StripFromGuestSnapshot(world.modData);
            changed |= ClassicCarrierEscrow.StripFromGuestSnapshot(world.modData);
            changed |= ClassicRentalJournal.StripFromGuestSnapshot(world.modData);
            if (liveSession == Guid.Empty)
            {
                if (world.modData?.Remove(tokenKey) == true) changed = true;
            }
            else
            {
                if (world.modData == null) world.modData = new Dictionary<string, string>();
                string expected = liveSession.ToString("N");
                if (!world.modData.TryGetValue(tokenKey, out string current) ||
                    !string.Equals(current, expected, StringComparison.Ordinal))
                {
                    world.modData[tokenKey] = expected;
                    changed = true;
                }
            }

            // Existing wire format and legacy worlds stay unchanged if neither operation was needed.
            if (!changed) return data;
            using (var result = new MemoryStream(data.Length + 128))
            {
                formatter.Serialize(result, world);
                return result.ToArray();
            }
        }
    }
}
