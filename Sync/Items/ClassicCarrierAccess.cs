namespace SailwindCoop.Sync
{
    // A failed native restore must never become an eligible checkout again.
    internal sealed class ClassicCarrierRollback
    {
        internal bool Required { get; private set; }

        internal bool TryRestore(System.Action restore, System.Action<System.Exception> report)
        {
            Required = true;
            try { restore(); }
            catch (System.Exception error) { report(error); return false; }
            Required = false;
            return true;
        }
    }

    internal static class ClassicCarrierAccess
    {
        internal static bool CanPay(int coin, int fee, int[] wallet) =>
            wallet != null && coin >= 0 && coin < wallet.Length && fee >= 0 && wallet[coin] >= fee;

        internal static bool DrySupport(float y, float seaLevel, float maxWave, float up) =>
            !float.IsInfinity(y) && !float.IsInfinity(seaLevel) && maxWave >= 0f &&
            y - seaLevel > maxWave + .2f && up >= .9f && up <= 1f;

        internal static bool FootprintFits(float low, float high) =>
            high >= low && high - low <= .3f;

        internal static bool Merchant(int carrier, int merchant, float distanceSquared) =>
            carrier >= 0 && carrier == merchant && distanceSquared >= 0f && distanceSquared <= 180f * 180f;

        internal static bool SavedPlacement(int expectedPrefab, int carrier, bool withdraw, int prefab,
            int slot, int crate, int parent, bool sold, bool nailed, float amount, int mission, float dockDistanceSquared) =>
            prefab == expectedPrefab && sold && !nailed && amount > 0f && mission < 0 && crate <= 0 && parent <= 0 &&
            (withdraw ? slot == -1 && dockDistanceSquared >= 0f && dockDistanceSquared <= 8f * 8f :
             slot == carrier + 100);

        // Native GoPointer ray is 1.8m from the eyes to the collider; our
        // replicated point is avatar root to crate center, so allow up to 4m.
        internal static bool LooseDeposit(bool actorHandOccupied, uint holder, bool obstructed, float distanceSquared) =>
            !actorHandOccupied && holder == 0 && !obstructed && distanceSquared >= 0f && distanceSquared <= 4f * 4f;
    }
}
