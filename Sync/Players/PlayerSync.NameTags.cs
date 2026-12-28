using System.Collections.Generic;
using UnityEngine;

namespace SailwindCoop.Sync
{
    public sealed partial class PlayerSync
    {
        internal void CollectRemoteIds(List<uint> ids)
        {
            ids.Clear();
            foreach (uint id in _remotes.Keys) ids.Add(id);
        }

        /// <summary>The head of an avatar that is on screen now, in the render frame.</summary>
        internal bool TryGetNameTagAnchor(uint netId, out Vector3 head, out int layer)
        {
            head = Vector3.zero;
            layer = 0;
            if (!_remotes.TryGetValue(netId, out RemoteAvatar a) || a.Go == null || a.WaitingForFirstPose ||
                !a.Go.activeInHierarchy) return false;
            head = GetAvatarShiftedHeadLocal(a);
            layer = a.Go.layer;
            return true;
        }
    }
}
