using System;

namespace SailwindCoop.Net
{
    /// <summary>
    /// Shared identity and sidecar key conventions for the built-in Co-op Guide scroll.
    /// Reuses the vanilla ShipItemScroll prefab (91) with a reserved amount value (100)
    /// outside the vanilla scroll directory range (0..4).
    /// </summary>
    public static class CoopGuideScrollPolicy
    {
        public const int PrefabIndex = 91;
        public const float ReservedAmount = 100f;
        public const string SidecarPrefix = "coop.guide.v1.belt.";

        public static bool IsGuide(int prefabIndex, float amount)
            => prefabIndex == PrefabIndex && !float.IsNaN(amount) && !float.IsInfinity(amount) &&
               Math.Abs(amount - ReservedAmount) < 0.01f;

        public static string SidecarKey(Guid playerId)
            => SidecarPrefix + playerId.ToString("N");

        public static bool IsReservedSidecar(string key)
            => key != null && key.StartsWith(SidecarPrefix, StringComparison.OrdinalIgnoreCase);
    }
}
