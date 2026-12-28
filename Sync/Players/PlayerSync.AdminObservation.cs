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
        internal bool DirectTeleportAvatarClear(Vector3 real)
        {
            // Remote models deliberately have no collision volumes. Test their
            // actual visible current roots without creating any gameplay collider.
            foreach(var pair in _remotes)
                if(TryGetObservationAvatar(pair.Key,out var avatar)&&
                    Net.AdminPlayerTeleportWire.Occupied(real,CoordSpace.LocalToReal(avatar.position)))return false;
            return true;
        }
        private bool TryGetObservationBodyOrigin(out Vector3 local)
        {
            var body=ResolveLocalPlayerBodyNow();
            local=body!=null?body.position+body.up*LocalHeadOffset():Vector3.zero;
            return body!=null;
        }
    }
}
