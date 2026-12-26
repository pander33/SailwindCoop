using System;

namespace SailwindCoop.Avatar
{
    /// <summary>
    /// Resolution-adaptive sizing and pixel scaling for the Character Studio window.
    /// Keeps the base 760x520 layout unchanged at 1280x720 and scales proportionally up
    /// on 1080p, 1440p, ultrawide and 4K displays while clamping safely to small windows.
    /// </summary>
    internal static class AvatarSelectLayout
    {
        internal const float BaseWindowWidth = 760f;
        internal const float BaseWindowHeight = 520f;
        internal const float BaseLeftColumnWidth = 266f;
        internal const float ReferenceScreenWidth = 1280f;
        internal const float ReferenceScreenHeight = 720f;
        internal const float MinScale = 1f;
        internal const float MaxScale = 4f;
        internal const float BaseScreenMargin = 24f;

        internal readonly struct Metrics
        {
            public readonly float Scale;
            public readonly float WindowX;
            public readonly float WindowY;
            public readonly float WindowWidth;
            public readonly float WindowHeight;
            public readonly float LeftColumnWidth;

            public Metrics(float scale, float x, float y, float width, float height, float leftColumnWidth)
            {
                Scale = scale;
                WindowX = x;
                WindowY = y;
                WindowWidth = width;
                WindowHeight = height;
                LeftColumnWidth = leftColumnWidth;
            }
        }

        internal static float ComputeScale(int screenWidth, int screenHeight)
        {
            if (screenWidth <= 0 || screenHeight <= 0) return MinScale;
            float byWidth = screenWidth / ReferenceScreenWidth;
            float byHeight = screenHeight / ReferenceScreenHeight;
            float raw = byWidth < byHeight ? byWidth : byHeight;
            if (raw < MinScale) return MinScale;
            if (raw > MaxScale) return MaxScale;
            return raw;
        }

        internal static Metrics Compute(int screenWidth, int screenHeight)
        {
            float scale = ComputeScale(screenWidth, screenHeight);
            float margin = BaseScreenMargin * scale;
            float maxW = Math.Max(1f, screenWidth - margin);
            float maxH = Math.Max(1f, screenHeight - margin);
            float w = (float)Math.Round(Math.Min(BaseWindowWidth * scale, maxW), MidpointRounding.AwayFromZero);
            float h = (float)Math.Round(Math.Min(BaseWindowHeight * scale, maxH), MidpointRounding.AwayFromZero);
            float x = (float)Math.Floor((screenWidth - w) * 0.5f);
            float y = (float)Math.Floor((screenHeight - h) * 0.5f);

            float innerW = Math.Max(1f, w - ScalePx(24f, scale));
            float targetLeft = ScalePx(BaseLeftColumnWidth, scale);
            float leftMax = (float)Math.Round(innerW * 0.40f, MidpointRounding.AwayFromZero);
            float leftMin = ScalePx(180f, scale);
            float leftW = targetLeft <= leftMax
                ? targetLeft
                : Math.Max(Math.Min(leftMin, innerW * 0.45f), leftMax);

            return new Metrics(scale, x, y, w, h, leftW);
        }

        internal static float ScalePx(float basePx, float scale)
        {
            return (float)Math.Round(basePx * scale, MidpointRounding.AwayFromZero);
        }

        internal static int ScaleInt(int basePx, float scale)
        {
            int scaled = (int)Math.Round(basePx * scale, MidpointRounding.AwayFromZero);
            return scaled < 1 ? 1 : scaled;
        }
    }
}
