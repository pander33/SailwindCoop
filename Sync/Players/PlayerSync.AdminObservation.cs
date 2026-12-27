using UnityEngine;

namespace SailwindCoop.Sync
{
    public sealed partial class PlayerSync
    {
        internal bool TryGetObservationAvatar(uint netId, out Transform target)
        {
            target=null;
            if(!_remotes.TryGetValue(netId,out var a)||a.Go==null||a.WaitingForFirstPose||!a.HasLastRecvSample||Time.unscaledTime-a.StateAt>5f)return false;
            target=a.Go.transform;return target.gameObject.activeInHierarchy;
        }
        private bool TryGetObservationBodyOrigin(out Vector3 local)
        {
            var body=ResolveLocalPlayerBodyNow();
            local=body!=null?body.position+body.up*LocalHeadOffset():Vector3.zero;
            return body!=null;
        }
    }
}
