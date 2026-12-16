namespace SailwindCoop.Net
{
    internal static class DedicatedDemand
    {
        // Eligibility only. The EO simulation, not this transport layer, knows
        // how the destination's current capacity determines completion.
        internal static bool Matches(MarketEvent ev, MarketPort acknowledged, float[] visible, float bonus)
        {
            if (ev.Demand < 0 || acknowledged.Port != ev.Demand || acknowledged.Supply == null || visible == null ||
                ev.Good < 0 || ev.Good >= visible.Length || ev.Good >= acknowledged.Supply.Length ||
                (!float.IsNaN(acknowledged.Bonus) && acknowledged.Bonus != bonus)) return false;
            float amount = acknowledged.Supply[ev.Good];
            return !float.IsInfinity(amount) && amount == visible[ev.Good];
        }
    }
}
