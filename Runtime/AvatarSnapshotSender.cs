using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    // Runs after PlayerControllerMirror.LateUpdate (order 0) so playerObserver has this frame's
    // final position/rotation, and before AvatarRigDriver.LateUpdate (order 100) so locomotion,
    // sitting, lying, and arm IK apply cleanly on the same frame.
    [DefaultExecutionOrder(50)]
    internal sealed class LocalAvatarUpdater : MonoBehaviour
    {
        internal CoopBehaviour Owner;
        private CoopLog.Repeat _failures;

        private void LateUpdate()
        {
            if (Owner == null || !Owner.isActiveAndEnabled) return;
            try { Owner.Players?.UpdateLocalThirdPersonAvatar(); }
            catch (System.Exception e)
            {
                Plugin.Logger.ReportError("[Coop] Updating local third-person avatar failed", e, ref _failures);
            }
        }
    }

    // PlayerControllerMirror copies the controller pose to the observer in LateUpdate.
    // Put only the sender after it so boat, item and remote avatar updates keep their order.
    [DefaultExecutionOrder(10000)]
    internal sealed class AvatarSnapshotSender : MonoBehaviour
    {
        internal CoopBehaviour Owner;
        private CoopLog.Repeat _failures;
        private CoopLog.Repeat _beltFailures;
        private CoopLog.Repeat _localBeltFailures;
        private CoopLog.Repeat _voiceFailures;
        private CoopLog.Repeat _modApiLateFailures;

        private void LateUpdate()
        {
            if (Owner == null || !Owner.isActiveAndEnabled) return;
            try { Owner.Belts?.LatePlaceLocal(Time.unscaledDeltaTime); }
            catch (System.Exception e)
            {
                Plugin.Logger.ReportError("[Coop] Updating local belt failed", e, ref _localBeltFailures);
            }
            if (Owner == null || !Owner.IsMultiplayerConnected || Owner.ClientAwaitingWorldSync) return;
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
            try { SailwindCoop.ModApi.ModApiRuntime.LateTick(Time.deltaTime); }
            catch (System.Exception e)
            {
                Plugin.Logger.ReportError("[Coop] ModApi late tick failed", e, ref _modApiLateFailures);
            }
        }
    }
}
