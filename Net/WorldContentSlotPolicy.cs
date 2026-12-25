namespace SailwindCoop.Net
{
    // Same-slot products are durable item/cargo offers, not consumable boxes.
    internal static class WorldContentSlotPolicy
    {
        // A registered same-slot product may be a native readable instrument.
        // Its physical page is independent of the protected purchase/quantity
        // fields; distinct consumable boxes and units never take this route.
        internal static bool AllowsScrollPresentation(bool freshHolderState, bool exactNativeItem,
            bool negotiated, bool isBox, int prefab, int unit, int capacity)
            => freshHolderState && exactNativeItem && negotiated && isBox && prefab > 0 && prefab == unit && capacity == 1;

        internal static bool TryResolve(byte op, int prefab, int unit, int capacity,
            bool isBox, int amount, out int grant)
        {
            grant = 0;
            if (amount <= 0 || amount > capacity) return false;
            if (op == 1)
            {
                if (!isBox || amount != capacity) return false;
                grant = prefab;
                return true;
            }
            if (op == 2 && isBox && prefab != unit)
            {
                grant = unit;
                return true;
            }
            if (op == 3 && !isBox && prefab == unit && amount == 1)
            {
                grant = unit;
                return true;
            }
            return false;
        }
    }
}
