using UnityEngine;

namespace SailwindCoop.Runtime
{
    // Resolve the target after native player mirror and avatar rig LateUpdates, before camera rendering.
    [DefaultExecutionOrder(250)]
    internal sealed class AdminObservationRenderDriver : MonoBehaviour
    {
        private AdminObservationController _owner;
        internal void Bind(AdminObservationController owner) => _owner=owner;
        private void LateUpdate() => _owner?.TickLate();
        private void OnDestroy() => _owner?.RigDestroyed(gameObject);
    }
}
