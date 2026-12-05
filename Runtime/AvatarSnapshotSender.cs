using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    // PlayerControllerMirror copies the controller pose to the observer in LateUpdate.
    // Put only the sender after it so boat, item and remote avatar updates keep their order.
    [DefaultExecutionOrder(10000)]
    internal sealed class AvatarSnapshotSender : MonoBehaviour
    {
        internal CoopBehaviour Owner;
        private CoopLog.Repeat _failures;
        private CoopLog.Repeat _beltFailures;
        private CoopLog.Repeat _voiceFailures;

        private void LateUpdate()
        {
            if (Owner == null || !Owner.isActiveAndEnabled) return;
            if (Owner.Net != null && Owner.Net.State == LinkState.Idle && Owner.Net.Role == Role.None) return;
            try { Owner.Belts?.LatePlace(); }
            catch (System.Exception e)
            {
                Plugin.Logger.ReportError("[Coop] Updating remote belts failed", e, ref _beltFailures);
            }
            try { Owner.Players.SendLocalPose(Time.unscaledDeltaTime); }
            catch (System.Exception e)
            {
                Plugin.Logger.ReportError("[Coop] Sending avatar snapshot failed", e, ref _failures);
            }
            try { Owner.Voice?.LatePlaceSpeakers(); }
            catch (System.Exception e)
            {
                Plugin.Logger.ReportError("[Coop] Updating voice speakers failed", e, ref _voiceFailures);
            }
        }
    }
}
