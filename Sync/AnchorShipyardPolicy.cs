namespace SailwindCoop.Sync
{
    internal static class AnchorShipyardPolicy
    {
        internal static bool AllowsReset(bool sharedWorld, bool hasShipyard, bool host, bool sameBody, bool heldOrAttached)
            => !sharedWorld || !hasShipyard || (host && sameBody && !heldOrAttached);
    }
}
