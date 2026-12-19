namespace SailwindCoop.WorldServer
{
    internal static class DedicatedGameplayPolicy
    {
        // Compatibility switches must not select a second simulation in a
        // live Dedicated world. The persisted profile enables the verified
        // rules; staged alternatives stay off. Do not apply to offline readers.
        private static readonly string[] RetiredKeys = {
            "DurableCommandWorld", "DurableNativeConsumptionV1", "DurableHandTransfersV1", "DurableRescueV1",
            "RequireScopedAuthorityV1", "AtomicNativeWater", "NativeOnsenPurchases", "AuthoritativeCargoTrade",
            "VanillaWarehouseCheckout", "AtomicNativeShipyard", "AuthoritativeCargoCarrierFees", "VanillaShelfReservations",
            "OwnerBoundFinancedCargo", "AllowCargoMarketReseed", "CrewMode", "SharedCrewWalletDefault", "SpawnPolicy",
            "MissionTimerMode", "AllowAllOnlineSleepFastForward",
        };

        internal static void RemoveRetiredKeys(System.Collections.Generic.Dictionary<string, object> fields,
            bool checkCargoConflict = false)
        {
            foreach (string key in RetiredKeys)
            {
                // Older conflicting cargo configurations still fail before a
                // provider can initialize. Individually these flags stay off.
                if (checkCargoConflict && (key == "AuthoritativeCargoTrade" || key == "VanillaWarehouseCheckout" ||
                    key == "AuthoritativeCargoCarrierFees" || key == "OwnerBoundFinancedCargo")) continue;
                fields.Remove(key);
            }
        }

        internal static void Apply(ServerConfig config)
        {
            config.CanonicalDedicatedGameplay = true;
            config.DurableCommandWorld = null;
            config.DurableNativeConsumptionV1 = null;
            config.DurableHandTransfersV1 = null;
            config.DurableRescueV1 = null;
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