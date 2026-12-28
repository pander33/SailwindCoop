using System;

namespace SailwindCoop.Runtime
{
    // The incoming collider flag is not the CharacterController.Move collision mask.
    // Solid flight retains the native flag; only explicit noclip borrows it.
    internal sealed class AdminBodyCollisionLease
    {
        private bool _owned,_original;
        internal bool Begin(bool noclip,bool native)
        {
            if(!noclip)return false;
            _original=native;_owned=true;return true;
        }
        internal bool TryRestore(out bool original)
        {
            original=_original;bool owned=_owned;_owned=false;return owned;
        }
    }

    // One return edge, regardless of ESC, lease revocation, disconnect or teardown.
    // Failing to find safe ground, asking for a reload and losing a network session are NOT release proofs.
    internal sealed class AdminBodyRecoveryGate
    {
        private bool _exitRequested,_applyAttempted,_releaseAcknowledged;
        internal bool RequiresReleaseAck=>_applyAttempted&&!_releaseAcknowledged;
        // Transport/client receipt failure cannot prove an operation was never committed.
        // Set this BEFORE attempting the send; only the exact authenticated cleanup ACK retires it.
        internal void ApplyAttempted()=>_applyAttempted=true;
        internal void AcceptReleaseAck()=>_releaseAcknowledged=true;
        // A collision-only correction is not a flight range limit. Never
        // raw-jump farther than ordinary NativeRescue pose continuity can accept.
        internal static bool NearbyFreeCollisionCorrection(float squaredDistance)=>
            !float.IsNaN(squaredDistance)&&!float.IsInfinity(squaredDistance)&&squaredDistance>=0f&&squaredDistance<=400f;
        internal static bool NativeMoverOwned(bool leased,int captured,int callback)=>
            leased&&captured!=0&&captured==callback;
        internal static bool PassiveShoreFrame(object capturedBoat,object observedBoat,bool embarked,bool smallTrigger,int frameDelay)=>
            ReferenceEquals(capturedBoat,observedBoat)&&!embarked&&!smallTrigger&&frameDelay<=0;
        internal static bool BothOnOriginalShore(int shore,int controllerParent,int observerParent)=>shore!=0&&controllerParent==shore&&observerParent==shore;
        internal void Reset(){_exitRequested=_applyAttempted=_releaseAcknowledged=false;}
        internal bool CanRelease(bool neverMoved,bool oldBodyGone,Func<bool> tryLand,Action holdNativeMotor,bool requestExit,Action evacuate)
        {
            if(neverMoved||oldBodyGone)return true;
            bool landed=false;try{landed=tryLand();}catch(Exception){/* fail closed */}
            if(landed)return true;
            holdNativeMotor();
            if(requestExit&&!_exitRequested)
            {
                _exitRequested=true; // the borrowed-world exit may synchronously enter Teardown again
                try{evacuate();}catch(Exception){_exitRequested=false;}
            }
            return false;
        }
    }
}
