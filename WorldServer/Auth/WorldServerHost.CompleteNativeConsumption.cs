namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        internal bool CompleteNativeConsumptionEnabled => Database.RequiresCompleteNativeConsumption;
    }
}