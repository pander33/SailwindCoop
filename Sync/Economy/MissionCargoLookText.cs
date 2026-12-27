using System;

namespace SailwindCoop.Sync
{
    internal static class MissionCargoLookText
    {
        // The native salt formatter may contain a quantity/condition line and
        // does not use ShipItem's mission formatter. Keep those native lines.
        internal static string Salt(string nativeText, string name, string destination, string due)
        {
            if (string.IsNullOrEmpty(destination) || string.IsNullOrEmpty(due)) return nativeText;
            string body = (nativeText ?? "").TrimEnd('\r', '\n');
            // A previously composed terminal route pair is replaced, not stacked.
            // LookUI normally starts fresh on every call; this also handles a
            // repeated projection without dropping the native condition text.
            int route = body.LastIndexOf("\nto ", StringComparison.Ordinal);
            if (route >= 0)
            {
                int next = body.IndexOf('\n', route + 1);
                if (next >= 0 && body.IndexOf("\ndue: ", route, StringComparison.Ordinal) == next &&
                    body.IndexOf('\n', next + 1) < 0)
                    body = body.Substring(0, route).TrimEnd('\r', '\n');
            }
            if (body.Length == 0) body = name ?? "";
            return body + "\nto " + destination + "\ndue: " + due;
        }
    }
}
