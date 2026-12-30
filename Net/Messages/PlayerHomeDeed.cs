using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace SailwindCoop.Net
{
    // Private schema inside the existing Scene state / WorldOperation envelopes. The home keeps the
    // mod's original case-sensitive id. A digest fits arbitrary configured home names into a Scene key
    // without truncating them; the full id is also checked after lookup.
    internal static class PlayerHomeDeed
    {
        internal const string Vendor = "com.yourname.playerhome", Adapter = "com.yourname.playerhome.deeds";
        internal const ushort Schema = 1, Key = 1;
        // A runtime capability, not a persisted deed schema/feature. 0x10000 belongs to the native catalog.
        internal const uint Flag = 0x20000u;
        internal static readonly uint Mod = ModIdHasher.ComputeModId(Adapter);
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);

        internal static bool ValidId(string id) => !string.IsNullOrWhiteSpace(id) && id.Length <= 128 &&
            id == id.Trim() && !Array.Exists(id.ToCharArray(), char.IsControl);

        internal static string Scene(string id)
        {
            if (!ValidId(id)) throw new ArgumentException("Invalid Player Home ID.");
            using var sha = SHA256.Create();
            return BitConverter.ToString(sha.ComputeHash(Utf8.GetBytes(id))).Replace("-", "").ToLowerInvariant();
        }

        internal static byte[] Encode(string id, Guid buyer, int price, bool adopt)
        {
            if (!ValidId(id) || buyer == Guid.Empty || price < 0 || adopt && price != 0)
                throw new ArgumentException("Invalid Player Home deed.");
            using var s = new MemoryStream(); using var w = new BinaryWriter(s, Utf8);
            w.Write((byte)1); w.Write(adopt); w.Write(buyer.ToByteArray()); w.Write(price); w.Write(id);
            return s.ToArray();
        }

        internal static bool Read(byte[] data, out string id, out Guid buyer, out int price, out bool adopt)
        {
            id = null; buyer = Guid.Empty; price = 0; adopt = false;
            if (data == null || data.Length < 24 || data.Length > 540) return false;
            try
            {
                using var s = new MemoryStream(data, false); using var r = new BinaryReader(s, Utf8);
                if (r.ReadByte() != 1) return false;
                byte kind = r.ReadByte(); if (kind > 1) return false;
                adopt = kind != 0; buyer = new Guid(r.ReadBytes(16)); price = r.ReadInt32(); id = r.ReadString();
                return s.Position == s.Length && buyer != Guid.Empty && price >= 0 && (!adopt || price == 0) && ValidId(id);
            }
            catch (Exception ex) when (ex is IOException || ex is ArgumentException || ex is FormatException) { return false; }
        }

        internal static bool CanUse(Guid buyer, Guid viewer, CrewRosterStateMsg roster)
        {
            if (buyer == Guid.Empty || viewer == Guid.Empty) return false;
            return buyer == viewer || roster != null && roster.LocalPlayerId == viewer && roster.CrewId != Guid.Empty &&
                roster.Members != null && Array.Exists(roster.Members, m => m != null && m.PlayerId == buyer);
        }
    }
}
