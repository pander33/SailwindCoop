namespace SailwindCoop.WorldServer
{
    internal static class DedicatedGameplayPolicy
    {
        // Compatibility switches must not select a second simulation in a
        // live Dedicated world. The persisted profile enables the verified
        // rules; staged alternatives stay off. Do not apply to offline readers.
        internal static void Apply(ServerConfig config)
        {
            config.DurableCommandWorld = null;
            config.DurableNativeConsumptionV1 = null;
            config.DurableHandTransfersV1 = null;
            config.RequireScopedAuthorityV1 = false;
            config.AtomicNativeWater = false;

            config.NativeOnsenPurchases = false;
            config.AuthoritativeCargoTrade = false;
            config.VanillaWarehouseCheckout = false;
            config.AtomicNativeShipyard = false;
            config.AuthoritativeCargoCarrierFees = false;
            config.VanillaShelfReservations = false;
            config.OwnerBoundFinancedCargo = false;
            config.AllowCargoMarketReseed = false;

            config.CrewMode = ServerConfig.CrewModeSoloTeams;
            config.SharedCrewWalletDefault = false;
            config.SpawnPolicy = ServerConfig.SpawnPolicyPlayerChoice;
            config.MissionTimerMode = ServerConfig.WorldTime;
            config.AllowAllOnlineSleepFastForward = true;
        }
    }
}