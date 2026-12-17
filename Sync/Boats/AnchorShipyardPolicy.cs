namespace SailwindCoop.Sync
{
    internal enum AnchorShipyardResetDecision
    {
        RunNative,
        Ignore,
        UnresolvedHull
    }

    /// <summary>A local shipyard must never reset all anchors in a shared world.</summary>
    internal static class AnchorShipyardPolicy
    {
        internal static AnchorShipyardResetDecision Decide(bool coOpWorld, bool hasYard, bool pierPreview,
            bool? sameBody, bool simulatesBoat, bool heldOrAttached)
        {
            if (!coOpWorld || !hasYard)
                return AnchorShipyardResetDecision.RunNative;
            if (!sameBody.HasValue)
                return AnchorShipyardResetDecision.UnresolvedHull;
            return !pierPreview && sameBody.Value && simulatesBoat && !heldOrAttached
                ? AnchorShipyardResetDecision.RunNative
                : AnchorShipyardResetDecision.Ignore;
        }
    }
}
