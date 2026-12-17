using SailwindCoop.Net;

namespace SailwindCoop.Sync
{
    // A once-only, same-frame reducer. Preview or the initial attached bit
    // cannot produce a mount. Replayed/failed transitions cannot be retried.
    internal sealed class NativeWallWitnessGate
    {
        private enum Phase { Invalid, Preview, Release, WroteAttach, PickUp, Spent }
        internal readonly NativeWallBasis Basis;
        internal readonly NativeWallAction Action;
        private readonly int _frame;
        private Phase _phase;

        internal NativeWallWitnessGate(NativeWallBasis basis, NativeWallAction action, int frame, bool initialEvidence)
        {
            Basis = basis; Action = action; _frame = frame;
            if (basis.IsValid && frame >= 0 && initialEvidence)
                _phase = action == NativeWallAction.Place ? Phase.Preview :
                    action == NativeWallAction.Detach ? Phase.PickUp : Phase.Invalid;
        }

        private bool Advance(Phase expected, Phase next, NativeWallBasis current, int frame, bool evidence)
        {
            bool accepted = _phase == expected && _frame == frame && Basis.Matches(current) && evidence;
            _phase = accepted ? next : Phase.Spent;
            return accepted;
        }

        internal bool ArmRelease(NativeWallBasis current, int frame, bool exactNativeRelease) =>
            Advance(Phase.Preview, Phase.Release, current, frame, exactNativeRelease);

        internal bool ObserveNativeAttach(NativeWallBasis current, int frame, bool originalWroteExactPose) =>
            Advance(Phase.Release, Phase.WroteAttach, current, frame, originalWroteExactPose);

        internal bool CompleteDrop(NativeWallBasis current, int frame, bool exactHandClearedAndPoseHeld) =>
            Advance(Phase.WroteAttach, Phase.Spent, current, frame, exactHandClearedAndPoseHeld);

        internal bool CompletePickup(NativeWallBasis current, int frame, bool exactHandAndAttachmentCleared) =>
            Advance(Phase.PickUp, Phase.Spent, current, frame, exactHandAndAttachmentCleared);
    }
}
