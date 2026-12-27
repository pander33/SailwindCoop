using System;

namespace SailwindCoop.Runtime
{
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
