using SailwindCoop.Avatar;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    public sealed partial class PlayerSync
    {
        // One local rig supplies both the visible sailor and first-person shadow. Never put it in
        // _remotes: crew counts, targeting and voice origins must not include self.
        private RemoteAvatar _localAvatar;
        private string _localAvatarKey;
        private float _localNpcRetryAt;
        private float _localAvatarLastYaw;
        private double _localAvatarLastYawTimeMs;
        private bool _localAvatarHaveYaw;
        private CoopSettingsLogic.LocalAvatarView _localView;
        private LocalAvatarRenderers _localRenderers;
        private bool LocalAvatarVisible => _localView == CoopSettingsLogic.LocalAvatarView.Visible;
        private Quaternion _localFirstPersonHeadLocalRot = Quaternion.identity;
        private bool _hasLocalFirstPersonHeadRot;
        private readonly AvatarActionOverlays _localActionOverlays = new AvatarActionOverlays();
        private const float LocalAvatarFreeCamShowDist = 0.55f;
        private const float LocalAvatarFreeCamHideDist = 0.45f;

        internal GameObject LocalAvatarObject()
            => LocalAvatarVisible && _localAvatar != null && _localAvatar.Go != null && _localAvatar.Go.activeInHierarchy
                ? _localAvatar.Go
                : null;
        internal Transform LocalAvatarBody()
            => LocalAvatarVisible && _localAvatar != null && _localAvatar.Go != null && _localAvatar.Go.activeInHierarchy
                ? (_localAvatar.Body != null ? _localAvatar.Body : _localAvatar.Go.transform)
                : null;

        private static void ObserveLocalHeldProp(AvatarActionOverlays overlays, RemoteAvatar avatar, ShipItem held)
        {
            if (overlays != null && overlays.ObserveHeldItem(held != null ? held.GetInstanceID() : 0))
            {
                avatar?.Rig?.CancelHeldItemShift();
                avatar?.BodyEffects.ClearHeldPipe();
            }
        }

        public void NotifyLocalActionVisual(PlayerSoundKind kind, byte flags = 0, byte param = 0)
        {
            if (LocalAvatarVisible && kind == PlayerSoundKind.PipeExhale && _localAvatar != null && _localAvatar.Go != null)
                _localAvatar.BodyEffects.TriggerPipeExhale(_localAvatar.Go.transform, Mathf.Clamp(param / 25f, 0.25f, 5.5f));
            ShipItem held = ItemSync.Instance?.LocalHeldItem;
            ObserveLocalHeldProp(_localActionOverlays, _localAvatar, held);
            var role = held != null ? NativePropContact.RoleOf(held) : AvatarActionOverlays.HeldPropRole.Other;
            if (!AvatarActionOverlays.MatchesHeldAction((byte)kind, role))
                return;
            _localActionOverlays.Notify((byte)kind, flags, param, Time.unscaledTime);
            if (LocalAvatarVisible && _localAvatar != null)
            {
                if (kind == PlayerSoundKind.PipeInhale)
                    _localAvatar.BodyEffects.SetPipeInhale((flags & 1) != 0);
                else if (kind == PlayerSoundKind.OarRow)
                    _localAvatar.BodyEffects.TriggerOarStroke();
            }
        }

        private void RefreshLocalAvatarAppearance()
        {
            if (_localAvatar == null) return;
            if (_localAvatar.Go == null)
            {
                _localAvatar = null;
                _localRenderers = null;
                _localView = CoopSettingsLogic.LocalAvatarView.Hidden;
                _localAvatarKey = null;
                return;
            }

            string key = ResolveAvatarKey(AvatarCatalog.CurrentSelection);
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
            else if (_localAvatar.NpcLoco == null && !NpcSkinLibrary.CanBuild)
            {
                _localAvatarKey = key;
                return;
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
            _localRenderers = null;
            _localView = CoopSettingsLogic.LocalAvatarView.Hidden;
            _localAvatarHaveYaw = false;
            _localFirstPersonHeadLocalRot = Quaternion.identity;
            _hasLocalFirstPersonHeadRot = false;
            _localActionOverlays.Clear();
        }

        private float SampleLocalAvatarTurnRate(bool available)
        {
            if (!available) { _localAvatarHaveYaw = false; return 0f; }
            Transform ctrl;
            try { ctrl = Refs.charController != null ? Refs.charController.transform : null; }
            catch { ctrl = null; }
            if (ctrl == null) { _localAvatarHaveYaw = false; return 0f; }

            double nowMs = _clock.LocalTimeMs;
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

        private static void SampleLocalDeckVelocity(
            out bool available,
            out float speedMps,
            out float forwardMps,
            out float strafeMps,
            out float vertMps)
        {
            available = false;
            speedMps = forwardMps = strafeMps = vertMps = 0f;
            CharacterController cc;
            try { cc = Refs.charController; }
            catch { return; }
            if (cc == null) return;
            available = true;
            if (!cc.enabled) return;

            Vector3 v = cc.velocity;
            Vector3 local = Quaternion.Inverse(cc.transform.rotation) * v;
            forwardMps = local.z;
            strafeMps = local.x;
            vertMps = local.y;
            speedMps = Mathf.Sqrt(forwardMps * forwardMps + strafeMps * strafeMps);
        }

        private Quaternion ResolveLocalHeadLookRotation(Transform body, Quaternion bodyWorldRot, bool sitting)
        {
            try
            {
                bool isVr = GameState.VREnabled || HelmVRCompat.IsVrActive;
                if (!isVr)
                {
                    // On desktop, Refs.ovrCameraRig always holds the player's true head pitch/yaw (even at 0° horizon)
                    // while BoatCamera or FreeCam reparents/moves CenterEyeAnchor.
                    Transform headRig = Refs.ovrCameraRig;
                    if (headRig != null)
                        return headRig.rotation;
                }
            }
            catch { }
            if (_hasLocalFirstPersonHeadRot && body != null)
                return body.rotation * _localFirstPersonHeadLocalRot;
            return sitting && body != null ? body.rotation : bodyWorldRot;
        }

        /// <summary>
        /// Poses the local sailor for first-person shadows and third-person/detached views.
        /// Native first-person props and cameras remain under the game's control.
        /// Runs at LateUpdate order 50: after PlayerControllerMirror (0) and before AvatarRigDriver (100).
        /// </summary>
        internal void UpdateLocalAvatar()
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
            bool adminObserver = CoopBehaviour.Instance?.AdminObservationActive == true;
            try
            {
                boatCamOn = BoatCamera.on;
                freeCamOrPhotoOn = adminObserver || FreeCamCompat.IsFreeCameraOn || FreeCamCompat.IsPhotoModeOpen;
            }
            catch { }

            bool cameraFarFromHead = false;
            if (!boatCamOn && !freeCamOrPhotoOn && playing && !loading && body != null)
            {
                Camera fpCam = PickRenderCamera();
                if (fpCam != null)
                {
                    _localFirstPersonHeadLocalRot = Quaternion.Inverse(body.rotation) * fpCam.transform.rotation;
                    _hasLocalFirstPersonHeadRot = true;
                }
            }
            else if (!boatCamOn && freeCamOrPhotoOn && body != null)
            {
                Camera cam = adminObserver ? CoopBehaviour.Instance.AdminObservation.RenderCamera : PickRenderCamera();
                if (cam != null)
                {
                    Vector3 headPos = body.position + body.up * LocalHeadOffset();
                    float distThresh = LocalAvatarVisible ? LocalAvatarFreeCamHideDist : LocalAvatarFreeCamShowDist;
                    cameraFarFromHead = (cam.transform.position - headPos).sqrMagnitude >= distThresh * distThresh;
                }
            }

            var view = CoopSettingsLogic.ResolveLocalAvatarView(playing, loading, body != null,
                boatCamOn, freeCamOrPhotoOn, cameraFarFromHead,
                QualitySettings.shadows != ShadowQuality.Disable && QualitySettings.shadowDistance > 0f);
            if (LocalAvatarVisible && view != CoopSettingsLogic.LocalAvatarView.Visible)
            {
                // Relinquish third-person instrument presentation and clear smoke/embers explicitly:
                // the rig no longer disappears when returning to the native first-person camera.
                _localAvatar?.Rig?.CancelHeldItemShift();
                _localAvatar?.BodyEffects.Clear();
            }
            if (view == CoopSettingsLogic.LocalAvatarView.Hidden)
            {
                if (_localAvatar != null && _localAvatar.Go != null && _localAvatar.Go.activeSelf)
                    _localAvatar.Go.SetActive(false);
                _localView = view;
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
                string key = ResolveAvatarKey(AvatarCatalog.CurrentSelection);
                _localAvatar = CreateLocalAvatar(key);
                if (_localAvatar == null || _localAvatar.Go == null) return;
                // Capture only factory-owned renderers, before belts, coins or effects are attached.
                _localRenderers = new LocalAvatarRenderers(_localAvatar, _primitiveShadowMaterial);
                newlyCreated = true;
            }

            RemoteAvatar a = _localAvatar;
            bool sitting = PlayerSit.Instance?.Sitting == true;
            bool lying = LocalLyingWorld(out Vector3 lieHeadWorld, out Vector3 lieDirWorld);
            Transform boat = CurrentBoat();
            bool crouch = sitting ? false : IsLocalCrouching();
            Quaternion bodyWorldRot = sitting && PlayerSit.Instance.TryGetBodyWorldRotation(boat, out Quaternion sitWorldRot)
                ? sitWorldRot
                : body.rotation;
            Quaternion lookWorldRot = ResolveLocalHeadLookRotation(body, bodyWorldRot, sitting);

            Transform root = a.Go.transform;
            root.position = body.position;
            root.rotation = bodyWorldRot;

            bool justActivated = newlyCreated || !a.Go.activeSelf;
            if (justActivated || _localView != view)
            {
                _localRenderers.SetShadowOnly(view == CoopSettingsLogic.LocalAvatarView.ShadowOnly);
                int visibleLayer = PickVisibleLayer();
                if (a.Go.layer != visibleLayer)
                    SetLayerRecursive(root, visibleLayer);
                if (!a.Go.activeSelf)
                    a.Go.SetActive(true);
                if (a.NpcFitPending)
                    a.NpcFitReadyFrame = Mathf.Max(a.NpcFitReadyFrame, Time.frameCount + 1);
            }
            _localView = view;

            bool hasLocalAnim = false;
            float moveSpeed = 0f, fwdMps = 0f, strafeMps = 0f, vertMps = 0f;
            if (!sitting)
                SampleLocalDeckVelocity(out hasLocalAnim, out moveSpeed, out fwdMps, out strafeMps, out vertMps);
            float turnRate = sitting ? 0f : SampleLocalAvatarTurnRate(hasLocalAnim);

            if (a.AnimMoving)
            {
                if (moveSpeed < 0.08f) a.AnimMoving = false;
            }
            else if (moveSpeed > 0.18f)
            {
                a.AnimMoving = true;
            }

            float activeScale = a.AnimMoving && moveSpeed > 1e-4f
                ? Mathf.Clamp(moveSpeed, 0f, 6f) / moveSpeed
                : 0f;
            a.NpcTargetSpeedMps = moveSpeed * activeScale;
            a.NpcTargetForwardMps = fwdMps * activeScale;
            a.NpcTargetStrafeMps = strafeMps * activeScale;
            a.NpcTargetVertMps = vertMps;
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

            long nowTick = _clock.ServerTick;
            byte localStepBits = StepSounds.SampleLocal();
            bool localGrounded = IsLocalGroundedForEmote(sitting, lying, localStepBits);
            if (_emote != EmoteId.None)
            {
                float emoteSecs = (nowTick - _emoteTick) / 1000f;
                if (AvatarEmoteMath.ShouldCancelEmote(
                        _emote, emoteSecs, moveSpeed, sitting, crouch, lying, StepSignal.Swims(localStepBits), localGrounded))
                    _emote = EmoteId.None;
            }

            _handProbe.Sample(body.position, bodyWorldRot);
            byte hands = localStepBits;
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

            bool chartNav = false;
            try { chartNav = !lying && !sitting && MapTableCamera.instance != null && MapTableCamera.instance.currentMap != null; }
            catch { }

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

            ApplyVisualOffset(a);

            if (a.NpcLoco != null)
            {
                bool pureSitNpc = !lying && a.Sitting && a.LeanMode == SitGeometry.LeanMode.None;
                bool inWater = StepSignal.Swims(a.Hands);
                bool ccGrounded = true;
                try
                {
                    CharacterController cc = Refs.charController;
                    if (cc != null && cc.enabled) ccGrounded = cc.isGrounded;
                }
                catch { }
                bool grounded = ccGrounded || StepSignal.Ground(a.Hands) != StepGround.None;
                bool knockedDown = lying && (CoopBehaviour.Instance?.Knockdown?.Down == true || StepSignal.IsKnockedDown(a.Hands));
                ShipItem localHeld = ItemSync.Instance?.LocalHeldItem;
                ComputeDeckTilt(boat, root, out float deckRoll, out float deckPitch);

                a.NpcLoco.SetPlanarVelocity(
                    (lying || a.Sitting) ? 0f : a.NpcTargetForwardMps,
                    (lying || a.Sitting) ? 0f : a.NpcTargetStrafeMps);
                a.NpcLoco.TargetVerticalMps = (lying || a.Sitting) ? 0f : a.NpcTargetVertMps;
                a.NpcLoco.InWater = !lying && inWater;
                a.NpcLoco.Grounded = lying || a.Sitting || grounded;
                a.NpcLoco.Lying = lying;
                a.NpcLoco.KnockedDown = knockedDown;
                a.NpcLoco.DeckRollDeg = deckRoll;
                a.NpcLoco.DeckPitchDeg = deckPitch;
                a.NpcLoco.ChillFactor = (lying || !LocalAvatarVisible) ? 0f : a.BodyEffects.LastChillFactor;
                a.NpcLoco.StormBrace = (lying || !LocalAvatarVisible) ? 0f : a.BodyEffects.LastStormBraceFactor;
                a.NpcLoco.TargetCarryHeavy = (!lying && !a.Sitting && localHeld != null && localHeld.big) ? 1f : 0f;
                a.NpcLoco.ActionOverlays = _localActionOverlays;
                a.NpcLoco.TargetCrouch = (lying || a.Sitting) ? 0f : a.AnimTargetCrouch;
                a.NpcLoco.TargetSit = pureSitNpc ? 1f : 0f;
                a.NpcLoco.TargetSitLedge = (pureSitNpc && a.SittingLedge) ? 1f : 0f;
                a.NpcLoco.TargetLeanBack = (!lying && a.Sitting && a.LeanMode == SitGeometry.LeanMode.Back) ? 1f : 0f;
                a.NpcLoco.TargetLeanRail = (!lying && a.Sitting && a.LeanMode == SitGeometry.LeanMode.Rail) ? 1f : 0f;
                a.NpcLoco.TargetChartLean = chartNav ? 1f : 0f;
                a.NpcLoco.TargetDrunk = lying ? 0f : a.Drunk;
                a.NpcLoco.TargetTurn = (lying || a.Sitting) ? 0f : a.AnimTargetTurn;
                float maxYaw = a.Sitting ? 75f : 65f;
                a.NpcLoco.TargetPitch = lying ? 0f : (chartNav ? -28f : Mathf.Clamp(LookPitch(a), -38f, 48f));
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

            Quaternion effectiveHeadRot = root.rotation;
            if (!lying)
            {
                float maxHeadYaw = a.Sitting ? 75f : 65f;
                float clampedPitch = chartNav ? -28f : Mathf.Clamp(LookPitch(a), -38f, 48f);
                float clampedYaw = Mathf.Clamp(LookYaw(a), -maxHeadYaw, maxHeadYaw);
                effectiveHeadRot = root.rotation * Quaternion.Euler(-clampedPitch, clampedYaw, 0f);
            }

            if (LocalAvatarVisible)
                a.BodyEffects.Tick(0u, root, a.Body, a.Head, effectiveHeadRot,
                    a.Rig != null && a.Rig.Ik != null ? a.Rig.Ik.RightHand : null,
                    boat, a.NpcTargetSpeedMps, lying, 0f, false, false, Voice.VoiceAvatarVisuals.WavesOff);

            bool suppressHandsForLie = lying || (offset != null && offset.LieBlend > 0.25f);
            bool emoteTookHand = false;
            bool showOfferCoin = false;
            AvatarArmIk ik = a.Rig != null ? a.Rig.Ik : null;
            if (ik != null)
            {
                a.Rig.Toast = 0f;
                bool right = !suppressHandsForLie && (a.Hands & PlayerStateMsg.HandRight) != 0;
                bool left = !suppressHandsForLie && (a.Hands & PlayerStateMsg.HandLeft) != 0;
                Vector3 rightTarget = a.HandR, leftTarget = a.HandL;
                bool rightEmote = false, leftEmote = false;
                bool rightHasWrist = false, leftHasWrist = false;
                AvatarPoseMath.BoneEuler rightWrist = default, leftWrist = default;

                EmotePose emotePose;
                ShipItem localHeldItem = ItemSync.Instance?.LocalHeldItem;
                float localThighLen = a.NpcLoco?.RigMap != null ? a.NpcLoco.RigMap.ThighLengthM : 0.42f;
                float localShinLen = a.NpcLoco?.RigMap != null ? a.NpcLoco.RigMap.ShinLengthM : 0.42f;
                if (!suppressHandsForLie && _emote != EmoteId.None &&
                    EmoteCatalog.Evaluate(
                        _emote,
                        (nowTick - _emoteTick) / 1000f,
                        nowTick,
                        LookPitch(a),
                        a.Drunk,
                        rightHandBusy: right || chartNav || (localHeldItem != null && !left),
                        localThighLen,
                        localShinLen,
                        out emotePose))
                {
                    if (!chartNav) a.Rig.Toast = emotePose.Toast;
                    if (emotePose.Right)
                    {
                        right = rightEmote = true;
                        rightTarget = emotePose.RightArm;
                        rightHasWrist = emotePose.HasRightWrist;
                        rightWrist = emotePose.RightWrist;
                    }
                    if (emotePose.Left && !left && !chartNav)
                    {
                        left = leftEmote = true;
                        leftTarget = emotePose.LeftArm;
                        leftHasWrist = emotePose.HasLeftWrist;
                        leftWrist = emotePose.LeftWrist;
                    }
                    ik.SetBodyAccent(in emotePose.SpineAdd, in emotePose.HeadAdd, emotePose.ShrugLift);
                    if (a.Rig.Loco != null)
                    {
                        a.Rig.Loco.AnyEmoteActive = true;
                        a.Rig.Loco.SetEmoteLowerBody(in emotePose);
                    }
                }
                else
                {
                    ik.ClearBodyAccent();
                    if (a.Rig.Loco != null)
                    {
                        a.Rig.Loco.AnyEmoteActive = false;
                        a.Rig.Loco.ClearEmoteLowerBody();
                    }
                }
                emoteTookHand = rightEmote || leftEmote;

                ik.SetTarget(true, right, rightTarget, rightEmote, smooth: rightEmote, rightHasWrist, rightWrist);
                ik.SetTarget(false, left, leftTarget, leftEmote, smooth: leftEmote, leftHasWrist, leftWrist);
                if (justActivated) ik.SnapToTargets();
                showOfferCoin = emoteTookHand && _emote == EmoteId.Offer;
            }

            if (a.Rig != null)
            {
                a.Rig.OwnerAvatar = a;
                a.Rig.NetId = 0u;
                a.Rig.BodyEffects = LocalAvatarVisible ? a.BodyEffects : null;
                a.Rig.HeadTransform = a.Head;
                a.Rig.HeadWorldRot = effectiveHeadRot;
                a.Rig.Lying = lying;
                a.Rig.EmoteActive = emoteTookHand;
                a.Rig.ShowOfferCoin = LocalAvatarVisible && showOfferCoin;
            }
            else if (a.Coin != null)
            {
                ShowCoin(a, null, false);
            }

            if (a.Head != null && !a.SkeletalHead && !lying)
            {
                Quaternion localHead = Quaternion.Inverse(root.rotation) * effectiveHeadRot;
                a.Head.localRotation = localHead;
            }
        }
    }
}
