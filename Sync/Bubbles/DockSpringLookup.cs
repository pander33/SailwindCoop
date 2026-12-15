using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Fallback dock lookup scoped to one synchronous vessel capture/checkpoint.
    /// No positions, rope lengths, or scene objects survive into the next capture.
    /// </summary>
    internal struct DockSpringLookup
    {
        private GPButtonDockMooring[] _docks;

        internal GPButtonDockMooring Find(SpringJoint spring)
        {
            if (spring == null) return null;
            if (_docks == null) _docks = Object.FindObjectsOfType<GPButtonDockMooring>();
            // Keep the first match in scene order, while checking the live joint
            // and active state. Newly spawned/activated docks appear next capture.
            for (int i = 0; i < _docks.Length; i++)
            {
                var dock = _docks[i];
                if (dock != null && dock.spring == spring && dock.gameObject.activeInHierarchy)
                    return dock;
            }
            return null;
        }
    }
}
