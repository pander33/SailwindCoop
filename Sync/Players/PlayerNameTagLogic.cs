using System;
using System.Text;

namespace SailwindCoop.Sync
{
    /// <summary>Distance, size and text rules of <see cref="PlayerNameTags"/>, without Unity types.</summary>
    internal static class PlayerNameTagLogic
    {
        internal const float FullDistance = 40f;
        internal const float FadeOutDistance = 500f;
        internal const int MaxNameLength = 32;

        private const float WorldHeight = 0.16f;       // metres, before the screen limits
        private const float MinScreenHeight = 0.017f;  // share of the view height
        private const float MaxScreenHeight = 0.034f;

        /// <summary>1 up to <see cref="FullDistance"/>, then a smooth fall to 0 at <see cref="FadeOutDistance"/>.</summary>
        internal static float Opacity(float distance) => Opacity(distance, 0f);

        /// <summary>Distance opacity dimmed by the game's screen blackout (<paramref name="screenFade"/> in 0..1).</summary>
        internal static float Opacity(float distance, float screenFade)
        {
            if (float.IsNaN(distance) || distance >= FadeOutDistance) return 0f;
            float fade = float.IsNaN(screenFade) ? 0f : screenFade;
            if (fade >= 1f) return 0f;
            float visibility = fade <= 0f ? 1f : 1f - fade;
            if (distance <= FullDistance) return visibility;
            float t = (distance - FullDistance) / (FadeOutDistance - FullDistance);
            return (1f - t * t * (3f - 2f * t)) * visibility;
        }

        /// <summary>
        /// Text height in metres at this depth. It shrinks with distance only until it reaches the
        /// smallest readable size on the screen: at 500 m a real-size label is less than a pixel.
        /// </summary>
        internal static float TextHeight(float depth, float verticalFovDegrees)
        {
            float view = (float)(2.0 * depth * Math.Tan(verticalFovDegrees * Math.PI / 360.0));
            return Math.Max(view * MinScreenHeight, Math.Min(WorldHeight, view * MaxScreenHeight));
        }

        /// <summary>One line without control characters, cut to <see cref="MaxNameLength"/>.</summary>
        internal static string CleanName(string raw)
        {
            var sb = new StringBuilder();
            foreach (char c in raw ?? "")
                if (!char.IsControl(c)) sb.Append(c);
            string name = sb.ToString().Trim();
            if (name.Length <= MaxNameLength) return name;
            int cut = MaxNameLength - 1;
            if (char.IsHighSurrogate(name[cut - 1])) cut--;
            return name.Substring(0, cut).TrimEnd() + "\u2026";
        }
    }
}
