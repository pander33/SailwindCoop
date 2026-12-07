using SailwindCoop.Avatar;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    public sealed partial class PlayerSync
    {
        // Local player's own avatar shown only in third-person / detached camera views; kept strictly
        // outside _remotes so crew counts, distances, targeting, and voice origins never include self.
        private RemoteAvatar _localAvatar;
        private string _localAvatarKey;
        private float _localNpcRetryAt;
        private float _localAvatarLastYaw;
        private double _localAvatarLastYawTimeMs;
        private bool _localAvatarHaveYaw;
        private bool _localAvatarVisible;
        private const float LocalAvatarFreeCamShowDist = 0.55f;
        private const float LocalAvatarFreeCamHideDist = 0.45f;

        internal GameObject LocalAvatarObject()
            => _localAvatar != null && _localAvatar.Go != null && _localAvatar.Go.activeInHierarchy
                ? _localAvatar.Go
                : null;
        internal Transform LocalAvatarBody()
            => _localAvatar != null && _localAvatar.Go != null && _localAvatar.Go.activeInHierarchy
                ? (_localAvatar.Body != null ? _localAvatar.Body : _localAvatar.Go.transform)
                : null;

        private void RefreshLocalAvatarAppearance()
        {
            if (_localAvatar == null) return;
            if (_localAvatar.Go == null)
            {
                _localAvatar = null;
                _localAvatarKey = null;
                return;
            }

            string key = ResolveBundleKey(AvatarCatalog.CurrentSelection);
            if (NpcAppearance.IsNpcKey(key))
            {
                if (_localAvatar.NpcLoco != null && _localAvatar.Body != null && NpcSkinLibrary.CanBuild)
                {
                    if (ResolveLocalPreview(key, out NpcAppearance resolved, out bool isLegacy,
                            out string legacyKey, out uint tintId, out string sig))
                    {
                        _localAvatarKey = key;
                        if (string.Equals(_localAvatar.AppliedAvatarSignature, sig, System.StringComparison.Ordinal))
                            return;
                        if (TryApplyResolvedNpcInPlace(_localAvatar, resolved, isLegacy, legacyKey, tintId, sig))
                        {
                            Plugin.Logger.LogInfo("[PlayerSync] Restyled local third-person NPC avatar in place");
                            return;
                        }
                    }
                }
                else if (_localAvatar.NpcLoco == null && !NpcSkinLibrary.CanBuild && NpcAppearance.IsNpcKey(_localAvatarKey))
                {
                    // Fallback avatar is already waiting for an NPC template; remember the updated key
                    // without tearing down and recreating the fallback on every slider change.
                    _localAvatarKey = key;
                    return;
                }
            }

            if (!string.Equals(_localAvatarKey, key, System.StringComparison.Ordinal))
                DestroyLocalAvatar();
        }

        private void DestroyLocalAvatar()
        {
            DestroyRemoteAvatarGo(_localAvatar);
            _localAvatar = null;
            _localAvatarKey = null;
            _localNpcRetryAt = 0f;
            _localAvatarVisible = false;
            _localAvatarHaveYaw = false;
        }

        private float SampleLocalAvatarTurnRate(bool available)
        {
            if (!available) { _localAvatarHaveYaw = false; return 0f; }
            Transform ctrl;
            try { ctrl = Refs.charController != null ? Refs.charController.transform : null; }
            catch { ctrl = null; }
            if (ctrl == null) { _localAvatarHaveYaw = false; return 0f; }

            double nowMs = _net != null ? _net.Clock.LocalTimeMs : Time.realtimeSinceStartup * 1000.0;
            float yaw = ctrl.localEulerAngles.y;
            float rate = 0f;
            if (_localAvatarHaveYaw)
            {
                float secs = (float)((nowMs - _localAvatarLastYawTimeMs) * 0.001);
                if (secs > 0.0001f) rate = Mathf.DeltaAngle(_localAvatarLastYaw, yaw) / secs;
            }
            _localAvatarLastYaw = yaw;
            _localAvatarLastYawTimeMs = nowMs;
            _localAvatarHaveYaw = true;
            return rate;
        }

        /// <summary>
        /// Renders the local player's own avatar while a third-person or detached camera is active
        /// (Sailwind's BoatCamera or FreeCameraAndWaterCollision), in both co-op and solo play.
        /// Runs at LateUpdate order 50: after PlayerControllerMirror (0) and before AvatarRigDriver (100).
        /// </summary>
        internal void UpdateLocalThirdPersonAvatar()
        {
            bool playing = false;
            bool loading = false;
            try
            {
                playing = GameState.playing;
                loading = GameState.currentlyLoading;
            }
            catch { }

            if (playing && !loading)
                EnsureLocalPlayer();

            Transform body = LocalPlayerBody;
            bool boatCamOn = false;
            bool freeCamOrPhotoOn = false;
            try
            {
                boatCamOn = BoatCamera.on;
                freeCamOrPhotoOn = FreeCamCompat.IsFreeCameraOn || FreeCamCompat.IsPhotoModeOpen;
            }
            catch { }

            bool cameraFarFromHead = false;
            if (!boatCamOn && freeCamOrPhotoOn && body != null)
            {
                Camera cam = PickRenderCamera();
                if (cam != null)
                {
                    Vector3 headPos = body.position + body.up * LocalHeadOffset();
                    float distThresh = _localAvatarVisible ? LocalAvatarFreeCamHideDist : LocalAvatarFreeCamShowDist;
                    cameraFarFromHead = (cam.transform.position - headPos).sqrMagnitude >= distThresh * distThresh;
                }
            }

            bool show = CoopSettingsLogic.ShouldShowLocalThirdPersonAvatar(playing, loading, body != null, boatCamOn, freeCamOrPhotoOn, cameraFarFromHead);
            if (!show)
            {
                if (_localAvatar != null && _localAvatar.Go != null && _localAvatar.Go.activeSelf)
                    _localAvatar.Go.SetActive(false);
                _localAvatarVisible = false;
                _localAvatarHaveYaw = false;
                return;
            }

            if (_localNpcRetryAt > 0f && Time.realtimeSinceStartup >= _localNpcRetryAt)
            {
                NpcSkinLibrary.Scan(force: false);
                if (NpcSkinLibrary.CanBuild)
                {
                    Plugin.Logger.LogInfo("[PlayerSync] NPC template captured — rebuilding local third-person avatar");
                    DestroyLocalAvatar();
                }
                else
                {
                    _localNpcRetryAt = Time.realtimeSinceStartup + NpcRetrySec;
                }
            }

            bool newlyCreated = false;
            if (_localAvatar == null || _localAvatar.Go == null)
            {
                string key = ResolveBundleKey(AvatarCatalog.CurrentSelection);
                _localAvatar = CreateLocalAvatar(key);
                if (_localAvatar == null || _localAvatar.Go == null) return;
                newlyCreated = true;
            }

            RemoteAvatar a = _localAvatar;
            bool sitting = PlayerSit.Instance?.Sitting == true;
            bool lying = LocalLyingWorld(out Vector3 lieHeadWorld, out Vector3 lieDirWorld);
            Transform boat = (sitting || lying) ? CurrentBoat() : null;
            bool crouch = sitting ? false : IsLocalCrouching();
            Quaternion bodyWorldRot = sitting && PlayerSit.Instance.TryGetBodyWorldRotation(boat, out Quaternion sitWorldRot)
                ? sitWorldRot
                : body.rotation;
            Quaternion lookWorldRot = bodyWorldRot;

            Transform root = a.Go.transform;
            root.position = body.position;
            root.rotation = bodyWorldRot;

            bool justActivated = newlyCreated || !a.Go.activeSelf;
            if (justActivated)
            {
                int visibleLayer = PickVisibleLayer();
                if (a.Go.layer != visibleLayer)
                    SetLayerRecursive(root, visibleLayer);
                a.Rig?.RestoreAnimPreRots();
                if (!a.Go.activeSelf)
                    a.Go.SetActive(true);
            }
            _localAvatarVisible = true;

            if (a.Head == null && a.PoseDriver != null && a.PoseDriver.Head != null)
                a.Head = a.PoseDriver.Head;

            bool hasLocalAnim = false;
            float moveSpeed = sitting ? 0f : LocalDeckSpeed(out hasLocalAnim);
            float turnRate = sitting ? 0f : SampleLocalAvatarTurnRate(hasLocalAnim);

            if (a.AnimMoving)
            {
                if (moveSpeed < 0.08f) a.AnimMoving = false;
            }
            else if (moveSpeed > 0.18f)
            {
                a.AnimMoving = true;
            }
            a.AnimTargetSpeed = a.AnimMoving ? 3f : 0f;
            a.NpcTargetSpeedMps = a.AnimMoving ? Mathf.Clamp(moveSpeed, 0f, 6f) : 0f;
            a.AnimTargetCrouch = crouch ? 1f : 0f;
            a.AnimTargetTurn = Mathf.Abs(turnRate) < 15f ? 0f : Mathf.Clamp(turnRate / 180f, -1f, 1f);

            a.HeadWorldRot = lookWorldRot;
            a.Sitting = sitting;
            if (!sitting)
            {
                a.SittingLedge = false;
                a.LeanMode = SitGeometry.LeanMode.None;
            }
            else
            {
                var lean = PlayerSit.Instance.Lean;
                a.LeanMode = lean;
                a.SittingLedge = lean == SitGeometry.LeanMode.None && PlayerSit.Instance.OnLedge;
            }

            float drunk = 0f;
            try { drunk = SitGeometry.NormalizeDrunkFactor((byte)Mathf.Clamp(Mathf.RoundToInt(PlayerNeeds.alcohol), 0, 100)); }
            catch { }
            a.Drunk = drunk;

            long nowTick = _net != null ? _net.Clock.ServerTick : 0L;
            if (_emote != EmoteId.None)
            {
                float emoteSecs = (nowTick - _emoteTick) / 1000f;
                if (emoteSecs >= EmoteCatalog.Duration(_emote) ||
                    (_emote != EmoteId.Offer && emoteSecs > 0.3f && moveSpeed > EmoteCancelSpeed))
                    _emote = EmoteId.None;
            }

            _handProbe.Sample(body);
            byte hands = 0;
            Vector3 handR = Vector3.zero, handL = Vector3.zero;
            if (_handProbe.HasRight && ToHandLocal(_handProbe.RightWorld, body.position, bodyWorldRot, out handR))
                hands |= PlayerStateMsg.HandRight;
            if (_handProbe.HasLeft && ToHandLocal(_handProbe.LeftWorld, body.position, bodyWorldRot, out handL))
                hands |= PlayerStateMsg.HandLeft;
            if (lying) hands |= PlayerStateMsg.Lying;
            if (sitting) hands |= PlayerStateMsg.Sitting;
            a.Hands = hands;
            a.HandR = handR;
            a.HandL = handL;

            AvatarVisualOffsetDriver offset = a.Rig != null ? a.Rig.Offset : null;
            if (offset != null)
            {
                offset.Lying = lying;
                offset.Sitting = a.Sitting && !lying;
                offset.LeanMode = (a.Sitting && !lying) ? a.LeanMode : SitGeometry.LeanMode.None;
                if (lying)
                {
                    Quaternion inv = Quaternion.Inverse(root.rotation);
                    offset.LieHead = inv * (lieHeadWorld - root.position);
                    offset.LieDir = inv * lieDirWorld;
                }
                offset.LieUp = boat;
            }

            if (justActivated)
            {
                a.AnimSpeed = a.Sitting ? 0f : a.AnimTargetSpeed;
                a.AnimTurn = a.Sitting ? 0f : a.AnimTargetTurn;
                a.AnimCrouch = a.Sitting ? 0f : a.AnimTargetCrouch;
            }
            ApplyAnimatorParams(a);
            if (justActivated && a.Animator != null)
                a.Animator.Update(0f);

            ApplyLookPitch(a);
            if (a.PoseDriver != null)
            {
                if (lying)
                {
                    a.PoseDriver.TargetPitch = 0f;
                    a.PoseDriver.TargetYaw = 0f;
                }
                a.PoseDriver.TargetChartLean = 0f;
                a.PoseDriver.TargetDrunk = lying ? 0f : a.Drunk;
                a.PoseDriver.VoicePitch = 0f;
                a.PoseDriver.VoiceRoll = 0f;
                a.PoseDriver.VoiceYaw = 0f;
            }

            ApplyVisualOffset(a);
            if (a.SitDriver != null)
            {
                bool pureSit = a.Sitting && a.LeanMode == SitGeometry.LeanMode.None && !lying;
                a.SitDriver.TargetSit = pureSit;
                a.SitDriver.TargetLedge = pureSit && a.SittingLedge;
                a.SitDriver.TargetLean = (a.Sitting && !lying) ? a.LeanMode : SitGeometry.LeanMode.None;
            }

            if (a.NpcLoco != null)
            {
                bool pureSitNpc = !lying && a.Sitting && a.LeanMode == SitGeometry.LeanMode.None;
                a.NpcLoco.TargetSpeedMps = (lying || a.Sitting) ? 0f : a.NpcTargetSpeedMps;
                a.NpcLoco.TargetCrouch = (lying || a.Sitting) ? 0f : a.AnimTargetCrouch;
                a.NpcLoco.TargetSit = pureSitNpc ? 1f : 0f;
                a.NpcLoco.TargetSitLedge = (pureSitNpc && a.SittingLedge) ? 1f : 0f;
                a.NpcLoco.TargetLeanBack = (!lying && a.Sitting && a.LeanMode == SitGeometry.LeanMode.Back) ? 1f : 0f;
                a.NpcLoco.TargetLeanRail = (!lying && a.Sitting && a.LeanMode == SitGeometry.LeanMode.Rail) ? 1f : 0f;
                a.NpcLoco.TargetChartLean = 0f;
                a.NpcLoco.TargetDrunk = lying ? 0f : a.Drunk;
                a.NpcLoco.TargetTurn = (lying || a.Sitting) ? 0f : a.AnimTargetTurn;
                float maxYaw = a.Sitting ? 75f : 60f;
                a.NpcLoco.TargetPitch = lying ? 0f : Mathf.Clamp(LookPitch(a), -35f, 45f);
                a.NpcLoco.TargetYaw = lying ? 0f : Mathf.Clamp(LookYaw(a), -maxYaw, maxYaw);
                a.NpcLoco.VoicePitch = 0f;
                a.NpcLoco.VoiceRoll = 0f;
                a.NpcLoco.VoiceYaw = 0f;
            }

            if (justActivated)
            {
                a.NpcLoco?.SnapToTargets();
                offset?.SnapToTargets();
            }

            if (a.NpcFitPending) FitNpcBody(a);

            bool emoteTookHand = false;
            AvatarArmIk ik = a.Rig != null ? a.Rig.Ik : null;
            if (ik != null)
            {
                bool right = !lying && (a.Hands & PlayerStateMsg.HandRight) != 0;
                bool left = !lying && (a.Hands & PlayerStateMsg.HandLeft) != 0;
                Vector3 rightTarget = a.HandR, leftTarget = a.HandL;
                bool rightEmote = false, leftEmote = false;

                EmotePose emotePose;
                if (!lying && _emote != EmoteId.None &&
                    EmoteCatalog.Evaluate(_emote, (nowTick - _emoteTick) / 1000f, LookPitch(a), out emotePose))
                {
                    if (emotePose.Right) { right = rightEmote = true; rightTarget = emotePose.RightArm; }
                    if (emotePose.Left) { left = leftEmote = true; leftTarget = emotePose.LeftArm; }
                }
                emoteTookHand = rightEmote || leftEmote;

                ik.SetTarget(true, right, rightTarget, rightEmote);
                ik.SetTarget(false, left, leftTarget, leftEmote);
                if (justActivated) ik.SnapToTargets();
                ShowCoin(a, ik, rightEmote && _emote == EmoteId.Offer);
            }

            if (a.Rig != null)
            {
                a.Rig.NetId = 0u;
                a.Rig.BodyEffects = null;
                a.Rig.HeadTransform = a.Head;
                a.Rig.HeadWorldRot = lookWorldRot;
                a.Rig.Lying = lying;
                a.Rig.EmoteActive = emoteTookHand;
            }

            if (a.Head != null && !a.HeadDrivenByAnimator && !lying)
            {
                Quaternion localHead = Quaternion.Inverse(root.rotation) * lookWorldRot;
                a.Head.localRotation = localHead;
            }
        }
    }
}
