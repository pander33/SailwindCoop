namespace SailwindCoop.Net
{
    // Same-slot products are durable item/cargo offers, not consumable boxes.
    internal static class WorldContentSlotPolicy
    {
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
