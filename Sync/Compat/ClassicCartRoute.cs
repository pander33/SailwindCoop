namespace SailwindCoop.Sync
{
    internal static class ClassicCartRoute
    {
        private const float NativeReachSquared = 180f * 180f;

        // EO CartDelivery.Hired (1.2.4) uses the merchant's carrier index
        // for its market's scenery island, or the real market horizon's
        // island index as a fallback outside that scenery hierarchy.
        internal static bool Matches(int marketIsland, int? sceneryIsland, int? merchantHorizon,
            int merchantCarrier, int carrier, float distanceSquared)
        {
            if (marketIsland < 0 || merchantCarrier < 0 || carrier != merchantCarrier ||
                !(distanceSquared >= 0f && distanceSquared <= NativeReachSquared)) return false;
            if (sceneryIsland.HasValue) return sceneryIsland.Value == marketIsland;
            return merchantHorizon == marketIsland && carrier == marketIsland;
        }
    }
}
