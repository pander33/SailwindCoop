using System;
using System.IO;
using System.Text.RegularExpressions;
using LiteNetLib.Utils;

namespace SailwindCoop.Net
{
    // These are behaviour contracts, not game versions. An unknown layout cannot advertise either.
    public enum ClassicMooringSchema : byte { None, LiveField, SavedField, SavedLength, Unsupported = 255 }

    internal static class ClassicGameCompatibility
    {
        private const uint LiveTag = 0x31434D53, SavedTag = 0x32434D53, LengthTag = 0x33434D53; // SMC1/SMC2/SMC3
        private const uint TagFamily = 0x00434D53; // SMC and any last character
        internal const string Family = "1.0.x (1.0.3 or later)";
        private static readonly Regex Release = new Regex(@"\A[vV]?([0-9]+\.[0-9]+\.[0-9]+(?:\.[0-9]+)?)(?:f[0-9]+)?\z");
        internal static bool TryRelease(string text, out Version value)
        {
            value = null;
            if (string.IsNullOrEmpty(text) || text.Length > 64) return false;
            var match = Release.Match(text);
            return match.Success && Version.TryParse(match.Groups[1].Value, out value);
        }
        internal static bool InFamily(string text)
            => TryRelease(text, out var v) && v.Major == 1 && v.Minor == 0 && v.Build >= 3;
        internal static bool Known(ClassicMooringSchema s)
            => s == ClassicMooringSchema.LiveField || s == ClassicMooringSchema.SavedField || s == ClassicMooringSchema.SavedLength;

        // Protocol 132 old peers ignore trailing bytes. Absence is not a successful ABI check:
        // it is only usable on the precise previously released 1.0.3 installation.
        internal static void Write(NetDataWriter writer, ClassicMooringSchema schema, byte[] layout)
        {
            if (schema == ClassicMooringSchema.None) return;
            if (!Known(schema) || layout == null || layout.Length != ClassicMooringLayout.DigestBytes)
                throw new InvalidDataException("Unverified native mooring contract.");
            writer.Put(schema == ClassicMooringSchema.LiveField ? LiveTag : schema == ClassicMooringSchema.SavedField ? SavedTag : LengthTag);
            writer.Put(layout);
        }

        internal static ClassicMooringSchema Read(NetDataReader reader, out byte[] layout)
        {
            layout = null;
            if (reader.AvailableBytes == 0) return ClassicMooringSchema.None;
            if (reader.AvailableBytes != sizeof(uint) + ClassicMooringLayout.DigestBytes) throw new InvalidDataException("Invalid native contract trailer.");
            uint tag = reader.GetUInt();
            layout = new byte[ClassicMooringLayout.DigestBytes];
            reader.GetBytes(layout, layout.Length);
            if (tag == LiveTag) return ClassicMooringSchema.LiveField;
            if (tag == SavedTag) return ClassicMooringSchema.SavedField;
            if (tag == LengthTag) return ClassicMooringSchema.SavedLength;
            // A layout added by a later mod build still has to reach the peer check, which answers with a reason.
            if ((tag & 0x00FFFFFF) == TagFamily) return ClassicMooringSchema.Unsupported;
            throw new InvalidDataException("Unknown native contract trailer.");
        }

        internal static string CheckPeer(ClassicMooringSchema local, ClassicMooringSchema remote, bool exactReleased103, byte[] localLayout, byte[] peerLayout)
        {
            if (!Known(local)) return "the local mooring or shipyard hooks could not be verified";
            if (localLayout == null || localLayout.Length != ClassicMooringLayout.DigestBytes)
                return "the local dock table is not ready; return to the title menu and try again";
            if (remote == ClassicMooringSchema.None)
                return exactReleased103 && local == ClassicMooringSchema.LiveField ? null
                    : "the other copy of Sailwind Co-op did not report its native compatibility; update the mod on both PCs";
            if (remote != local) return "native mooring save layouts differ; use matching game builds";
            return ClassicMooringLayout.Matches(localLayout, peerLayout) ? null
                : "the registered dock order or positions differ; use the same compatible world and mods";
        }

        internal static string CheckHello(string host, string guest, ClassicMooringSchema local, ClassicMooringSchema remote, bool legacyHost, byte[] localLayout, byte[] peerLayout)
        {
            if (!InFamily(host) || !InFamily(guest)) return "Classic co-op requires Sailwind " + Family;
            return CheckPeer(local, remote, legacyHost && host == "1.0.3" && guest == host, localLayout, peerLayout);
        }
    }
}
