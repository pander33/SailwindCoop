using System;
using SailwindCoop.Net;

namespace SailwindCoop.Runtime
{
    /// <summary>What a player is told if the mod did not start. Admission verifies actual contracts separately.</summary>
    public static class StartupText
    {
        public const string SupportedGame = ClassicGameCompatibility.Family;

        public static string Describe(string gameVersion, string fault)
        {
            string game = string.IsNullOrWhiteSpace(gameVersion) ? "unknown" : gameVersion.Trim();
            if (ClassicGameCompatibility.InFamily(game))
                return "Sailwind Co-op did not start on this game (" + game + ").\n" + FirstLine(fault) +
                       "\nDetails are in BepInEx/LogOutput.log.";
            string advice = "Check that your game and mod versions match.";
            if (ClassicGameCompatibility.TryRelease(game, out Version actual))
                advice = actual < new Version(1, 0, 3) ? "Update the game to play co-op."
                    : "Update Sailwind Co-op to a version that supports Sailwind " + game + ".";
            return "Sailwind Co-op did not start: this build supports Sailwind " + SupportedGame +
                   ", this game is " + game + ".\n" + advice;
        }

        private static string FirstLine(string fault)
        {
            if (string.IsNullOrEmpty(fault)) return "The co-op component was not created.";
            int end = fault.IndexOf('\n');
            string line = (end < 0 ? fault : fault.Substring(0, end)).Trim();
            return line.Length > 160 ? line.Substring(0, 160) + "..." : line;
        }
    }
}
