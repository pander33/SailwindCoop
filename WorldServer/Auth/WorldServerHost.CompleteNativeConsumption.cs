namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        // CNC3 includes durable mushroom recovery; an older complete-food
        // checkpoint can be read but must never advertise this live contract.
        internal bool CompleteNativeConsumptionEnabled =>
            Database.RequiresCompleteNativeConsumption && Database.RequiresMushroomDelivery;
    }
}