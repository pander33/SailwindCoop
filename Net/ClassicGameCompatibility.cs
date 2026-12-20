using System;
using System.IO;
using System.Text.RegularExpressions;
using LiteNetLib.Utils;

namespace SailwindCoop.Net
{
    // These are behaviour contracts, not game versions. An unknown layout cannot advertise either.
    public enum ClassicMooringSchema : byte { None, LiveField, SavedField }

    internal static class ClassicGameCompatibility
    {
        private const uint LiveTag = 0x31434D53, SavedTag = 0x32434D53; // SMC1/SMC2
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
            => s == ClassicMooringSchema.LiveField || s == ClassicMooringSchema.SavedField;

        // Protocol 132 old peers ignore trailing bytes. Absence is not a successful ABI check:
        // it is only usable on the precise previously released 1.0.3 installation.
        internal static void Write(NetDataWriter writer, ClassicMooringSchema schema)
        {
            if (schema == ClassicMooringSchema.None) return;
            if (!Known(schema)) throw new InvalidDataException("Unknown native mooring contract.");
            writer.Put(schema == ClassicMooringSchema.LiveField ? LiveTag : SavedTag);
        }

        internal static ClassicMooringSchema Read(NetDataReader reader)
        {
            if (reader.AvailableBytes == 0) return ClassicMooringSchema.None;
            if (reader.AvailableBytes != sizeof(uint)) throw new InvalidDataException("Invalid native contract trailer.");
            uint tag = reader.GetUInt();
            if (tag == LiveTag) return ClassicMooringSchema.LiveField;
            if (tag == SavedTag) return ClassicMooringSchema.SavedField;
            throw new InvalidDataException("Unknown native contract trailer.");
        }

        internal static string CheckPeer(ClassicMooringSchema local, ClassicMooringSchema remote, bool exactReleased103)
        {
            if (!Known(local)) return "the local mooring or shipyard hooks could not be verified";
            if (remote == ClassicMooringSchema.None)
                return exactReleased103 && local == ClassicMooringSchema.LiveField ? null
                    : "the other copy of Sailwind Co-op did not report its native compatibility; update the mod on both PCs";
            return remote == local ? null : "native mooring save layouts differ; use matching game builds";
        }

        internal static string CheckHello(string host, string guest, ClassicMooringSchema local, ClassicMooringSchema remote, bool legacyHost)
        {
            if (!InFamily(host) || !InFamily(guest)) return "Classic co-op requires Sailwind " + Family;
            return CheckPeer(local, remote, legacyHost && host == "1.0.3" && guest == host);
        }
    }
}
