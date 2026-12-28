namespace SailwindCoop.Net
{
    /// <summary>What an untouched copy of one game prefab is saved as: the start state of a given item.</summary>
    internal sealed class ItemTemplate
    {
        internal int Prefab, SavedId;
        internal string Component = "", Name = "", Category = "";
        internal float Health, Amount;
        /// <summary>Larger horizontal side in metres.</summary>
        internal float Footprint;
        /// <summary>One of the five extra saved values is not zero.</summary>
        internal bool HasExtras;

        internal bool SameAs(ItemTemplate other) =>
            other != null && Prefab == other.Prefab && SavedId == other.SavedId && Component == other.Component &&
            Name == other.Name && Health.Equals(other.Health) && Amount.Equals(other.Amount) && HasExtras == other.HasExtras;
    }
}
