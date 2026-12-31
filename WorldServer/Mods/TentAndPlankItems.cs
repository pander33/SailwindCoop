namespace SailwindCoop.WorldServer
{
    /// <summary>What Tent and Plank uses up: 217 lumber (vanilla), 640 plank bundle, 641 plank, 642 canvas pack,
    /// 644 pole bundle, 645 pallet and its halves. 643, a pole, is only moved and cut.</summary>
    internal static class TentAndPlankItems
    {
        internal static bool UsesUp(int prefab) =>
            prefab == 217 || prefab >= 640 && prefab <= 642 || prefab == 644 || prefab == 645;
    }
}