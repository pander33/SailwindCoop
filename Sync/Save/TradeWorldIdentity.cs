using System;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Derives a deterministic world GUID from a dedicated server WorldId string so all peers
    /// share the same trade-sale journal identity across bubble handovers without persisting state locally.
    /// </summary>
    public static class TradeWorldIdentity
    {
        public const string SaveKey = "SailwindCoop.DedicatedTradeWorld";

        public static Guid Derive(string worldId)
        {
            if (string.IsNullOrWhiteSpace(worldId)) return Guid.Empty;
            string trimmed = worldId.Trim();
            if (Guid.TryParse(trimmed, out Guid parsed) && parsed != Guid.Empty)
                return parsed;

            return Hash("SailwindCoop.WorldId:" + trimmed);
        }

        public static Guid DeriveDedicated(string worldId, ulong epoch)
        {
            if (epoch == 0) return Guid.Empty;
            Guid original = Derive(worldId);
            if (original == Guid.Empty || epoch == 1) return original;
            return Hash("SailwindCoop.DedicatedTrade:" + original.ToString("N") +
                ":" + epoch.ToString(CultureInfo.InvariantCulture));
        }

        public static bool MatchesDedicated(string worldId, ulong epoch, Guid offered)
            => offered != Guid.Empty && offered == DeriveDedicated(worldId, epoch);

        private static Guid Hash(string source)
        {
            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(source));
                byte[] bytes = new byte[16];
                Buffer.BlockCopy(hash, 0, bytes, 0, 16);
                bytes[7] = (byte)((bytes[7] & 0x0F) | 0x50);
                bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
                var result = new Guid(bytes);
                return result != Guid.Empty ? result : new Guid(1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1);
            }
        }
    }
}
