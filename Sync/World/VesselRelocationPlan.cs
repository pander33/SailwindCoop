using SailwindCoop.Net;

namespace SailwindCoop.Sync
{
    // Physics authority and a personal recovery are independent. In particular,
    // both a passenger and an observer receive RequestId == 0.
    internal readonly struct VesselRelocationPlan
    {
        internal enum PlayerAction { None, StayAboard, GoAshore }

        internal readonly PlayerAction Player;
        private readonly float? _waterLevel;

        private VesselRelocationPlan(PlayerAction player, float? waterLevel)
        {
            Player = player;
            _waterLevel = waterLevel;
        }

        internal static VesselRelocationPlan LocalDebug =>
            new VesselRelocationPlan(PlayerAction.StayAboard, null);

        internal static VesselRelocationPlan FromServer(VesselLifecycleStateMsg msg)
        {
            PlayerAction player = msg.PoseEpoch == 0 ? PlayerAction.None :
                msg.StayAboard ? PlayerAction.StayAboard : PlayerAction.GoAshore;
            return new VesselRelocationPlan(player, msg.Manifest?.Damage?.WaterLevel);
        }

        internal bool PlaceAshore(bool wasSunk) =>
            Player == PlayerAction.GoAshore || (Player == PlayerAction.StayAboard && wasSunk);

        internal bool TryGetWater(bool wasSunk, out float water)
        {
            water = RemoteBoatWaterInterpolation.ClampWater(_waterLevel ?? 0f);
            return _waterLevel.HasValue || wasSunk;
        }

        // A shore recovery runs separately from the hull so a newer broadcast
        // for the same boat cannot cancel the player's pending landing.
        internal bool RideWithVessel => Player == PlayerAction.StayAboard;
    }
}
