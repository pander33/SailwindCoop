using System;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    internal static class WorldPauseCommand
    {
        internal const string Usage = "Usage: pause [on|off]";

        // The text console separates a verb from its argument at the first literal space.
        // Match only the built-in pause verb. Mod commands and help keep their original route.
        internal static bool TryGetArgument(WorldAdminSubType type, string input, out string argument)
        {
            argument = (input ?? "").Trim();
            if (type == WorldAdminSubType.PauseToggle) return true;
            if (type != WorldAdminSubType.None) return false;
            int space = argument.IndexOf(' ');
            string verb = space < 0 ? argument : argument.Substring(0, space);
            if (!string.Equals(verb, "pause", StringComparison.OrdinalIgnoreCase)) return false;
            argument = space < 0 ? "" : argument.Substring(space + 1).Trim();
            return true;
        }

        // A missing value means toggle in the authoritative kernel, never "invert my last snapshot".
        internal static bool TryGetIntent(string value, out bool? paused)
        {
            paused = null;
            if (string.IsNullOrEmpty(value)) return true;
            if (string.Equals(value, "on", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(value, "true", StringComparison.OrdinalIgnoreCase)) { paused = true; return true; }
            if (string.Equals(value, "off", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(value, "false", StringComparison.OrdinalIgnoreCase)) { paused = false; return true; }
            return false;
        }
    }
}
