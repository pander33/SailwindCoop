using System;
using System.Reflection;
using HarmonyLib;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Local seated posture ("sit where you look"). Raycasts from the player's gaze to find a deck,
    /// ground, dock, bench, gunwale, or free placed <see cref="ShipItem"/> (barrel, crate, box,
    /// furniture), anchors the controller in <c>walkCol</c>-local space on boats or real space on land,
    /// disables capsule walking while keeping free head look, and restores a safe standing position when
    /// getting up or if a seated item is picked up or moved.
    /// </summary>
    public sealed class PlayerSit
    {
        public static PlayerSit Instance { get; private set; }

        private const float MaxSeatReach = 3.2f;
        private const float MaxLeanReach = 2.4f;
        private const float MaxSeatUp = 1.15f;
        private const float MaxSeatDown = 1.10f;
        private const int SeatMask = -604165;
        private const float StandMoveHoldSecs = 0.22f;
        private const float SitGlideSec = 0.25f;
        private const float EdgePullback = 0.08f;
        private const float LedgeProbeDist = 0.40f;
        private const float LedgeDropThreshold = 0.22f;
        private const float WallProbeDist = 0.42f;
        private const float MaxReturnDistSqr = 12.25f;
        private const float MaxSeatItemDriftSqr = 0.1225f;

        private struct SeatHit
        {
            public Vector3 Point;
            public Vector3 Normal;
            public float Distance;
            public ShipItem Item;
        }

        private static readonly RaycastHit[] ProbeHits = new RaycastHit[128];
        private static readonly FieldInfo FieldCurrentBoat = AccessTools.Field(typeof(PlayerEmbarkerNew), "currentBoat");

        private PlayerEmbarkerNew _embarker;
        private Transform _anchorParent;
        private Vector3 _anchorLocalPos;
        private Vector3 _anchorRealPos;
        private Vector3 _glideStartLocal;
        private Vector3 _glideStartReal;
        private Vector3 _standReturnLocalPos;
        private Vector3 _standReturnRealPos;
        private Vector3 _seatForwardLocal = Vector3.forward;
        private ShipItem _seatItem;
        private Transform _seatItemFrame;
        private Vector3 _seatItemStartPos;
        private bool _anchorIsWorld;
        private bool _hasStandReturn;
        private float _glideT;
        private float _moveHoldSecs;
        private float _yawTurnRemaining;

        internal float FeetOffset { get; private set; } = 0.6f;
        internal int IgnoreCrouchFrame { get; private set; } = -1;

        public bool Sitting { get; private set; }
        public bool OnLedge { get; private set; }
        public SitGeometry.LeanMode Lean { get; private set; }
        public bool Leaning => Sitting && Lean != SitGeometry.LeanMode.None;

        public PlayerSit()
        {
            Instance = this;
        }

        private PlayerEmbarkerNew Embarker()
        {
            if (_embarker == null) _embarker = UnityEngine.Object.FindObjectOfType<PlayerEmbarkerNew>();
            return _embarker;
        }

        /// <summary>Whether the local player can enter a seated pose right now.</summary>
        public bool CanSitNow() => CanEnterPoseNow(allowFromPose: false);

        private bool CanEnterPoseNow(bool allowFromPose)
        {
            var coop = CoopBehaviour.Instance;
            return GameState.playing &&
                   !GameState.currentlyLoading &&
                   GameState.inBed == null &&
                   !GameState.sleeping &&
                   !GameState.recovering &&
                   !PlayerSwimming.swimming &&
                   coop?.Knockdown?.Down != true &&
                   coop?.HostPause?.Frozen != true &&
                   Refs.charController != null &&
                   ((allowFromPose && Sitting) || (Refs.charController.enabled && Refs.charController.isGrounded));
        }

        /// <summary>Sit down where looking (or switch from Lean), else stand up if currently seated.</summary>
        public void Toggle()
        {
            if (Sitting && !Leaning) StandUp();
            else if (Leaning)
            {
                if (!TrySit(fromExistingPose: true)) StandUp();
            }
            else TrySit();
        }

        /// <summary>Lean against a looked-at railing or wall (or switch from Sit), else stand up if already leaning.</summary>
        public void ToggleLean()
        {
            if (Leaning) StandUp();
            else if (Sitting)
            {
                if (!TryLean(fromExistingPose: true)) StandUp();
            }
            else TryLean();
        }

        /// <summary>Attempt to sit at the looked-at surface or item (or directly underfoot as fallback).</summary>
        public bool TrySit(bool fromExistingPose = false)
        {
            if (Sitting && !Leaning) return true;
            if (!CanEnterPoseNow(fromExistingPose)) return false;

            CharacterController cc = Refs.charController;
            Transform ctrl = cc.transform;
            FeetOffset = MeasureFeetOffset(cc, ctrl);

            bool onBoat = TryResolveFrame(ctrl, out Transform physicsFrame, out Transform renderFrame);
            Vector3 up = onBoat && physicsFrame != null ? physicsFrame.up : Vector3.up;
            Vector3 feetWorld = ctrl.position - up * FeetOffset;
            GetGazeRays(ctrl, up, onBoat, physicsFrame, renderFrame, out Ray physicsRay, out Vector3 lookHoriz);

            if (!FindSeatSurface(physicsRay, feetWorld, up, cc, ctrl, onBoat, physicsFrame, renderFrame,
                    out Vector3 seatPoint, out ShipItem seatItem))
                return false;

            ProbeSurroundings(seatPoint, lookHoriz, up, cc, ctrl, onBoat, physicsFrame, renderFrame, seatItem,
                out bool dropForward, out bool dropBack, out bool wallForward, out bool wallBack);

            SitGeometry.ChooseSeatFacing(dropForward, dropBack, wallForward, wallBack, out bool flipToBack, out bool onLedge);
            Vector3 seatForward = flipToBack ? -lookHoriz : lookHoriz;

            if (onLedge)
            {
                Vector3 pullbackOrigin = seatPoint - seatForward * EdgePullback + up * 0.15f;
                if (TryRaycastNearestValid(pullbackOrigin, -up, 0.35f, cc, ctrl, onBoat, physicsFrame, renderFrame,
                        includeItems: true, ignoreItem: null, out SeatHit pullHit))
                {
                    float floorY = Vector3.Dot(seatPoint, up);
                    float pullY = Vector3.Dot(pullHit.Point, up);
                    if (Mathf.Abs(pullY - floorY) <= 0.08f &&
                        HasSeatedHeadroom(pullHit.Point, up, cc, ctrl, onBoat, physicsFrame, renderFrame))
                    {
                        seatPoint = pullHit.Point;
                        if (pullHit.Item != null) seatItem = pullHit.Item;
                    }
                }
            }

            BeginPoseAnchor(ctrl, seatPoint + up * FeetOffset, seatForward, onBoat, physicsFrame, renderFrame,
                seatItem, flipToBack ? 180f : 0f, onLedge, SitGeometry.LeanMode.None,
                preserveStandReturn: fromExistingPose && Sitting);

            Plugin.Logger?.LogInfo("[PlayerSit] sat down (onLedge=" + OnLedge + ", flip=" + flipToBack +
                                  ", world=" + _anchorIsWorld + ", item=" + (seatItem != null ? seatItem.name : "none") + ")");
            return true;
        }

        /// <summary>Attempt to lean against a looked-at railing/bulwark or wall/mast.</summary>
        public bool TryLean(bool fromExistingPose = false)
        {
            if (Leaning) return true;
            if ((Sitting && !fromExistingPose) || !CanEnterPoseNow(fromExistingPose)) return false;

            CharacterController cc = Refs.charController;
            Transform ctrl = cc.transform;
            FeetOffset = MeasureFeetOffset(cc, ctrl);

            bool onBoat = TryResolveFrame(ctrl, out Transform physicsFrame, out Transform renderFrame);
            Vector3 up = onBoat && physicsFrame != null ? physicsFrame.up : Vector3.up;
            Vector3 feetWorld = ctrl.position - up * FeetOffset;
            GetGazeRays(ctrl, up, onBoat, physicsFrame, renderFrame, out Ray physicsRay, out Vector3 lookHoriz);

            if (!FindLeanSurface(physicsRay, lookHoriz, feetWorld, up, cc, ctrl, onBoat, physicsFrame, renderFrame,
                    fromExistingPose ? -0.55f : 0.35f, out SeatHit wallHit))
                return false;

            float normalDotUp = Vector3.Dot(wallHit.Normal, up);
            Vector3 horizOut = ProjectHorizontal(-wallHit.Normal, up);
            if (horizOut.sqrMagnitude < 1e-4f) horizOut = lookHoriz;

            Vector3 wallAtApproxFeet = wallHit.Point - up * Vector3.Dot(wallHit.Point - feetWorld, up);
            Vector3 baseProbeXZ = wallAtApproxFeet - horizOut * SitGeometry.LeanBackStandoff;
            if (!TryRaycastNearestValid(baseProbeXZ + up * 0.55f, -up, 1.80f,
                    cc, ctrl, onBoat, physicsFrame, renderFrame, includeItems: false, ignoreItem: null, out SeatHit baseFloorHit))
                return false;

            float baseRel = Vector3.Dot(baseFloorHit.Point - feetWorld, up);
            float minDown = fromExistingPose ? -1.10f : -0.35f;
            if (baseRel < minDown || baseRel > 0.35f)
                return false;

            float hitRelY = Vector3.Dot(wallHit.Point - baseFloorHit.Point, up);
            Vector3 wallAtFeet = wallHit.Point - up * hitRelY;
            float feetY = Vector3.Dot(baseFloorHit.Point, up);

            bool dropBeyond = !TryRaycastNearestValid(
                                  wallAtFeet + horizOut * 0.45f + up * 1.35f, -up, 1.80f,
                                  cc, ctrl, onBoat, physicsFrame, renderFrame,
                                  includeItems: false, ignoreItem: null, out SeatHit beyondHit) ||
                              Vector3.Dot(beyondHit.Point, up) < feetY - 0.25f;

            bool wallAboveRail = TrySphereCastBlocked(
                wallAtFeet + up * 1.48f - horizOut * 0.25f, 0.10f, horizOut, 0.65f,
                cc, ctrl, onBoat, physicsFrame, renderFrame, includeItems: false, ignoreItem: null);

            SitGeometry.LeanMode mode = SitGeometry.ChooseLeanMode(hitRelY, normalDotUp, dropBeyond, wallAboveRail, out bool flipToBack);
            if (mode == SitGeometry.LeanMode.None) return false;

            Vector3 floorPoint = baseFloorHit.Point;
            if (mode == SitGeometry.LeanMode.Rail)
            {
                Vector3 railProbeXZ = wallAtFeet - horizOut * SitGeometry.LeanRailStandoff;
                if (!TryRaycastNearestValid(railProbeXZ + up * 0.55f, -up, 1.50f,
                        cc, ctrl, onBoat, physicsFrame, renderFrame, includeItems: false, ignoreItem: null, out SeatHit railFloorHit))
                    return false;
                if (Mathf.Abs(Vector3.Dot(railFloorHit.Point - baseFloorHit.Point, up)) > 0.35f)
                    return false;
                floorPoint = railFloorHit.Point;
            }

            if (!HasStandingHeadroom(floorPoint, cc, ctrl, onBoat, physicsFrame))
                return false;

            if (TrySphereCastBlocked(floorPoint + up * 0.30f, 0.18f, up, 0.85f,
                    cc, ctrl, onBoat, physicsFrame, renderFrame, includeItems: true, ignoreItem: null))
                return false;

            if ((floorPoint - feetWorld).sqrMagnitude > (MaxLeanReach + 0.6f) * (MaxLeanReach + 0.6f))
                return false;

            Vector3 seatForward = flipToBack ? -horizOut : horizOut;
            Vector3 curFwd = ProjectHorizontal(ctrl.forward, up);
            if (curFwd.sqrMagnitude < 1e-4f) curFwd = seatForward;
            float turnDeg = Vector3.SignedAngle(curFwd, seatForward, up);

            BeginPoseAnchor(ctrl, floorPoint + up * FeetOffset, seatForward, onBoat, physicsFrame, renderFrame,
                null, turnDeg, false, mode, preserveStandReturn: fromExistingPose && Sitting);

            Plugin.Logger?.LogInfo("[PlayerSit] leaning (mode=" + Lean + ", world=" + _anchorIsWorld + ")");
            return true;
        }

        private void BeginPoseAnchor(
            Transform ctrl,
            Vector3 targetCtrlPos,
            Vector3 seatForward,
            bool onBoat,
            Transform physicsFrame,
            Transform renderFrame,
            ShipItem seatItem,
            float turnDeg,
            bool onLedge,
            SitGeometry.LeanMode lean,
            bool preserveStandReturn = false)
        {
            bool keepReturn = preserveStandReturn && _hasStandReturn &&
                              _anchorIsWorld == !(onBoat && physicsFrame != null) &&
                              (!onBoat || ReferenceEquals(_anchorParent, physicsFrame));
            if (onBoat && physicsFrame != null)
            {
                _anchorIsWorld = false;
                _anchorParent = physicsFrame;
                if (!keepReturn) _standReturnLocalPos = ctrl.localPosition;
                _glideStartLocal = ctrl.localPosition;
                _anchorLocalPos = physicsFrame.InverseTransformPoint(targetCtrlPos);
                _seatForwardLocal = ProjectHorizontal(physicsFrame.InverseTransformDirection(seatForward), Vector3.up).normalized;
                if (_seatForwardLocal.sqrMagnitude < 1e-4f) _seatForwardLocal = Vector3.forward;
            }
            else
            {
                _anchorIsWorld = true;
                _anchorParent = null;
                if (!keepReturn) _standReturnRealPos = CoordSpace.LocalToReal(ctrl.position);
                _glideStartReal = CoordSpace.LocalToReal(ctrl.position);
                _anchorRealPos = CoordSpace.LocalToReal(targetCtrlPos);
                _seatForwardLocal = seatForward;
            }

            _seatItem = seatItem;
            if (seatItem != null)
            {
                if (onBoat && renderFrame != null)
                {
                    _seatItemFrame = renderFrame;
                    _seatItemStartPos = renderFrame.InverseTransformPoint(seatItem.transform.position);
                }
                else
                {
                    _seatItemFrame = null;
                    _seatItemStartPos = CoordSpace.LocalToReal(seatItem.transform.position);
                }
            }
            else
            {
                _seatItemFrame = null;
            }

            _hasStandReturn = true;
            _glideT = 0f;
            _yawTurnRemaining = turnDeg;
            _moveHoldSecs = 0f;
            OnLedge = onLedge;
            Lean = lean;
            Sitting = true;

            PlayerSitPatches.ClearMoveThrottle();
            Refs.SetPlayerControl(false);
        }

        /// <summary>Exit the seated pose, restore a safe standing spot if appropriate, and release control.</summary>
        public void StandUp(bool restorePosition = true)
        {
            bool wasSitting = Sitting;
            bool wasLedge = OnLedge;
            bool wasLean = Lean != SitGeometry.LeanMode.None;
            bool wasWorld = _anchorIsWorld;
            bool wasOnItem = _seatItem != null;
            Transform parent = _anchorParent;
            bool hasReturn = _hasStandReturn;
            Vector3 returnLocal = _standReturnLocalPos;
            Vector3 returnReal = _standReturnRealPos;

            Sitting = false;
            OnLedge = false;
            Lean = SitGeometry.LeanMode.None;
            _moveHoldSecs = 0f;
            _anchorParent = null;
            _seatItem = null;
            _seatItemFrame = null;
            _hasStandReturn = false;
            _glideT = 0f;
            _yawTurnRemaining = 0f;

            if (!wasSitting) return;

            CharacterController cc = Refs.charController;
            if (restorePosition && cc != null && hasReturn)
            {
                Transform ctrl = cc.transform;
                bool shifting = wasWorld && (GameState.waitingForShift || CoordSpace.ShiftingThisFrame);
                if (!shifting)
                {
                    bool frameValid = wasWorld ? ctrl.parent != null && GameState.currentBoat == null
                                               : parent != null && ctrl.parent == parent && GameState.currentBoat != null;
                    if (frameValid)
                    {
                        Vector3 up = (!wasWorld && parent != null) ? parent.up : Vector3.up;
                        Vector3 curFeet = ctrl.position - up * FeetOffset;
                        bool needReturn = wasLedge || wasOnItem || wasLean || !HasStandingHeadroom(curFeet, cc, ctrl, !wasWorld, parent);
                        if (needReturn)
                        {
                            if (!wasWorld)
                            {
                                if ((returnLocal - ctrl.localPosition).sqrMagnitude <= MaxReturnDistSqr)
                                    ctrl.localPosition = returnLocal;
                            }
                            else
                            {
                                Vector3 targetWorld = CoordSpace.RealToLocal(returnReal);
                                if ((targetWorld - ctrl.position).sqrMagnitude <= MaxReturnDistSqr)
                                    ctrl.position = targetWorld;
                            }
                        }
                    }
                }
            }

            PlayerSitPatches.ClearMoveThrottle();
            RestorePlayerControl();
            Plugin.Logger?.LogInfo("[PlayerSit] stood up");
        }

        /// <summary>Returns the locked torso/legs facing in world coordinates for the active seat.</summary>
        public bool TryGetBodyWorldRotation(Transform boat, out Quaternion worldRot)
        {
            worldRot = Quaternion.identity;
            if (!Sitting) return false;

            if (!_anchorIsWorld)
            {
                Transform frame = boat != null ? boat : _anchorParent;
                if (frame == null) return false;
                Vector3 up = frame.up;
                Vector3 fwd = ProjectHorizontal(frame.TransformDirection(_seatForwardLocal), up);
                if (fwd.sqrMagnitude < 1e-4f) return false;
                worldRot = Quaternion.LookRotation(fwd.normalized, up);
                return true;
            }

            Vector3 worldFwd = ProjectHorizontal(_seatForwardLocal, Vector3.up);
            if (worldFwd.sqrMagnitude < 1e-4f) return false;
            worldRot = Quaternion.LookRotation(worldFwd.normalized, Vector3.up);
            return true;
        }

        /// <summary>Drive hotkey toggling, automatic stand-up checks, smooth glide, and seat anchor each frame.</summary>
        public void Tick()
        {
            bool toggled = false;
            KeyCode key = Plugin.Cfg.SitKey.Value;
            if (key != KeyCode.None && Input.GetKeyDown(key) && EmoteAllowed())
            {
                Toggle();
                toggled = true;
            }
            KeyCode leanKey = Plugin.Cfg.LeanKey.Value;
            if (!toggled && leanKey != KeyCode.None && Input.GetKeyDown(leanKey) && EmoteAllowed())
                ToggleLean();

            if (!Sitting) return;

            var coop = CoopBehaviour.Instance;
            CharacterController cc = Refs.charController;
            if (!GameState.playing ||
                GameState.currentlyLoading ||
                GameState.inBed != null ||
                GameState.sleeping ||
                GameState.recovering ||
                PlayerSwimming.swimming ||
                coop?.PlayingCoop != true ||
                coop?.Knockdown?.Down == true ||
                cc == null)
            {
                StandUp(restorePosition: CanRestoreStandPosition());
                return;
            }

            Transform ctrl = cc.transform;
            if (!_anchorIsWorld && (_anchorParent == null || ctrl.parent != _anchorParent || GameState.currentBoat == null))
            {
                StandUp(restorePosition: false);
                return;
            }
            if (_anchorIsWorld && GameState.currentBoat != null)
            {
                StandUp(restorePosition: false);
                return;
            }

            if (_seatItem != null && !IsSeatItemStillThere())
            {
                StandUp(true);
                return;
            }

            if (cc.enabled || (Refs.ovrController != null && Refs.ovrController.enabled))
                Refs.SetPlayerControl(false);

            bool inputFree = coop != null && !GameState.inCursorMenu && !coop.CoopMenuOpen &&
                             coop.GameMenu?.WorldMenuOpen != true && !coop.WorldGameplayPaused;
            if (inputFree)
            {
                if (Input.GetKeyDown(KeyCode.Space) || GameInput.GetKeyDown(InputName.Jump))
                {
                    StandUp(true);
                    return;
                }
                if (GameInput.GetKeyDown(InputName.Crouch))
                {
                    IgnoreCrouchFrame = Time.frameCount;
                    StandUp(true);
                    return;
                }

                bool moving = GameInput.GetKey(InputName.MoveUp) ||
                              GameInput.GetKey(InputName.MoveDown) ||
                              GameInput.GetKey(InputName.MoveLeft) ||
                              GameInput.GetKey(InputName.MoveRight) ||
                              Mathf.Abs(GameInput.GetPrimaryHorizontal()) > 0.5f ||
                              Mathf.Abs(GameInput.GetPrimaryVertical()) > 0.5f;
                if (moving)
                {
                    _moveHoldSecs += Time.unscaledDeltaTime;
                    if (_moveHoldSecs >= StandMoveHoldSecs)
                    {
                        StandUp(true);
                        return;
                    }
                }
                else
                {
                    _moveHoldSecs = 0f;
                }
            }
            else
            {
                _moveHoldSecs = 0f;
            }

            if (Time.timeScale > 0f && coop?.WorldGameplayPaused != true)
            {
                float stepDt = Mathf.Min(Time.deltaTime, 0.1f);
                _glideT = Mathf.MoveTowards(_glideT, 1f, stepDt / SitGlideSec);
                float s = Mathf.SmoothStep(0f, 1f, _glideT);

                if (!(_anchorIsWorld && (GameState.waitingForShift || CoordSpace.ShiftingThisFrame)))
                {
                    if (!_anchorIsWorld && _anchorParent != null && ctrl.parent == _anchorParent)
                        ctrl.localPosition = Vector3.Lerp(_glideStartLocal, _anchorLocalPos, s);
                    else if (_anchorIsWorld)
                        ctrl.position = CoordSpace.RealToLocal(Vector3.Lerp(_glideStartReal, _anchorRealPos, s));
                }

                if (Mathf.Abs(_yawTurnRemaining) > 0.01f)
                {
                    float maxStep = (180f / SitGlideSec) * stepDt;
                    float step = Mathf.Sign(_yawTurnRemaining) * Mathf.Min(Mathf.Abs(_yawTurnRemaining), maxStep);
                    _yawTurnRemaining -= step;
                    if (Refs.observerMirror != null)
                    {
                        Refs.observerMirror.transform.Rotate(0f, step, 0f, Space.Self);
                        ctrl.localRotation = Refs.observerMirror.transform.localRotation;
                    }
                    else
                    {
                        ctrl.Rotate(0f, step, 0f, Space.Self);
                    }
                }
            }
        }

        /// <summary>Reset sit state on world unload or session stop.</summary>
        public void Clear() => StandUp(restorePosition: CanRestoreStandPosition());

        private static bool CanRestoreStandPosition()
            => GameState.playing &&
               !GameState.currentlyLoading &&
               GameState.inBed == null &&
               !GameState.sleeping &&
               !GameState.recovering &&
               !PlayerSwimming.swimming &&
               CoopBehaviour.Instance?.Knockdown?.Down != true;

        private bool IsSeatItemStillThere()
        {
            if (_seatItem == null) return false;
            bool onBoat = !_anchorIsWorld;
            if (!IsSittableItem(_seatItem, onBoat, _anchorParent, _seatItemFrame))
                return false;

            if (!onBoat && (GameState.waitingForShift || CoordSpace.ShiftingThisFrame))
                return true;

            Vector3 curPos = (onBoat && _seatItemFrame != null)
                ? _seatItemFrame.InverseTransformPoint(_seatItem.transform.position)
                : CoordSpace.LocalToReal(_seatItem.transform.position);
            return (curPos - _seatItemStartPos).sqrMagnitude <= MaxSeatItemDriftSqr;
        }

        private void RestorePlayerControl()
        {
            try
            {
                var coop = CoopBehaviour.Instance;
                bool held = GameState.inBed != null || GameState.sleeping || GameState.recovering ||
                            (SleepSync.Instance != null && SleepSync.Instance.ClientAsleep) ||
                            (coop?.HostPause != null && coop.HostPause.Frozen);
                if (coop?.HostPause is HostPauseSync pause && (pause.Frozen || coop.Pause?.Active == true))
                    pause.RestoreControlWhenReady();
                else if (!held && Refs.charController != null && Refs.ovrController != null)
                    Refs.SetPlayerControl(true);
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[PlayerSit] RestorePlayerControl failed: " + e.Message);
            }
        }

        private static bool EmoteAllowed()
        {
            var coop = CoopBehaviour.Instance;
            return coop != null &&
                   coop.PlayingCoop &&
                   GameState.playing &&
                   !GameState.currentlyLoading &&
                   !GameState.inCursorMenu &&
                   !coop.CoopMenuOpen &&
                   coop.GameMenu?.WorldMenuOpen != true &&
                   !coop.WorldGameplayPaused;
        }

        private bool TryResolveFrame(Transform ctrl, out Transform physicsFrame, out Transform renderFrame)
        {
            physicsFrame = null;
            renderFrame = null;
            if (GameState.currentBoat == null || ctrl == null || ctrl.parent == null) return false;

            var embarker = Embarker();
            var embark = embarker != null ? FieldCurrentBoat?.GetValue(embarker) as EmbarkBoat : null;
            if (embark != null && embark.worldBoat == GameState.currentBoat && embark.walkCol == ctrl.parent)
            {
                physicsFrame = embark.walkCol;
                renderFrame = embark.worldBoat;
                return true;
            }
            return false;
        }

        private static float MeasureFeetOffset(CharacterController cc, Transform ctrl)
        {
            float scaleY = ctrl != null ? ctrl.lossyScale.y : 1f;
            float offset = (cc.height * 0.5f - cc.center.y) * scaleY;
            if (float.IsNaN(offset) || float.IsInfinity(offset) || offset < 0.35f || offset > 1.2f)
                return 0.6f;
            return offset;
        }

        private static void GetGazeRays(
            Transform ctrl,
            Vector3 up,
            bool onBoat,
            Transform physicsFrame,
            Transform renderFrame,
            out Ray physicsRay,
            out Vector3 lookHoriz)
        {
            Camera cam = CoopBehaviour.Instance?.Players?.PickRenderCamera();
            Ray renderRay = cam != null
                ? new Ray(cam.transform.position, cam.transform.forward)
                : new Ray(ctrl.position + up * 0.8f, ctrl.forward);

            physicsRay = (onBoat && renderFrame != null && physicsFrame != null)
                ? new Ray(
                    physicsFrame.TransformPoint(renderFrame.InverseTransformPoint(renderRay.origin)),
                    physicsFrame.TransformDirection(renderFrame.InverseTransformDirection(renderRay.direction)).normalized)
                : new Ray(renderRay.origin, renderRay.direction.normalized);

            lookHoriz = ProjectHorizontal(physicsRay.direction, up);
            if (lookHoriz.sqrMagnitude < 1e-4f)
                lookHoriz = ProjectHorizontal(ctrl.forward, up);
            lookHoriz = lookHoriz.sqrMagnitude > 1e-4f ? lookHoriz.normalized : Vector3.forward;
        }

        private static bool FindLeanSurface(
            Ray physicsRay,
            Vector3 lookHoriz,
            Vector3 feetWorld,
            Vector3 up,
            CharacterController cc,
            Transform ctrl,
            bool onBoat,
            Transform physicsFrame,
            Transform renderFrame,
            float minRelY,
            out SeatHit wallHit)
        {
            if (TryRaycastNearestValid(physicsRay.origin, physicsRay.direction, MaxLeanReach, cc, ctrl, onBoat,
                    physicsFrame, renderFrame, includeItems: false, ignoreItem: null, out wallHit) &&
                IsLeanWallCandidate(wallHit, feetWorld, up, minRelY))
            {
                return true;
            }

            float[] heights = { 0.95f, 0.62f, 0.15f };
            for (int i = 0; i < heights.Length; i++)
            {
                Vector3 origin = feetWorld + up * heights[i] - lookHoriz * 0.10f;
                if (TryRaycastNearestValid(origin, lookHoriz, 1.65f, cc, ctrl, onBoat,
                        physicsFrame, renderFrame, includeItems: false, ignoreItem: null, out wallHit) &&
                    IsLeanWallCandidate(wallHit, feetWorld, up, minRelY))
                {
                    return true;
                }
            }

            wallHit = default(SeatHit);
            return false;
        }

        private static bool IsLeanWallCandidate(SeatHit hit, Vector3 feetWorld, Vector3 up, float minRelY)
        {
            float relY = Vector3.Dot(hit.Point - feetWorld, up);
            float dotUp = Vector3.Dot(hit.Normal, up);
            return !float.IsNaN(relY) && !float.IsInfinity(relY) &&
                   relY >= minRelY && relY <= 2.20f &&
                   Mathf.Abs(dotUp) <= 0.45f;
        }

        private static Vector3 ProjectHorizontal(Vector3 vec, Vector3 up)
        {
            Vector3 flat = Vector3.ProjectOnPlane(vec, up);
            return flat.sqrMagnitude > 1e-6f ? flat.normalized : Vector3.zero;
        }

        private static bool FindSeatSurface(
            Ray physicsRay,
            Vector3 feetWorld,
            Vector3 up,
            CharacterController cc,
            Transform ctrl,
            bool onBoat,
            Transform physicsFrame,
            Transform renderFrame,
            out Vector3 seatPoint,
            out ShipItem seatItem)
        {
            seatPoint = feetWorld;
            seatItem = null;

            if (TryRaycastNearestValid(physicsRay.origin, physicsRay.direction, MaxSeatReach, cc, ctrl, onBoat,
                    physicsFrame, renderFrame, includeItems: true, ignoreItem: null, out SeatHit lookHit))
            {
                float dotUp = Vector3.Dot(lookHit.Normal, up);
                if (dotUp >= 0.65f)
                {
                    if (ValidateCandidate(lookHit.Point, feetWorld, up, cc, ctrl, onBoat, physicsFrame, renderFrame))
                    {
                        seatPoint = lookHit.Point;
                        seatItem = lookHit.Item;
                        return true;
                    }
                }
                else if (dotUp >= -0.15f)
                {
                    float hitRelY = Vector3.Dot(lookHit.Point - feetWorld, up);
                    if (hitRelY >= -0.25f && hitRelY <= MaxSeatUp)
                    {
                        Vector3 stepDir = ProjectHorizontal(physicsRay.direction, up);
                        if (stepDir.sqrMagnitude < 1e-4f) stepDir = ProjectHorizontal(-lookHit.Normal, up);
                        if (stepDir.sqrMagnitude > 1e-4f)
                        {
                            Vector3 topOrigin = lookHit.Point + stepDir.normalized * 0.14f + up * 0.65f;
                            if (TryRaycastNearestValid(topOrigin, -up, 0.90f, cc, ctrl, onBoat, physicsFrame, renderFrame,
                                    includeItems: true, ignoreItem: null, out SeatHit topHit) &&
                                Vector3.Dot(topHit.Normal, up) >= 0.65f &&
                                ValidateCandidate(topHit.Point, feetWorld, up, cc, ctrl, onBoat, physicsFrame, renderFrame))
                            {
                                Vector3 checkTarget = topHit.Point + up * 0.18f;
                                Vector3 toCheck = checkTarget - physicsRay.origin;
                                float dist = toCheck.magnitude;
                                bool blocked = dist > 0.08f &&
                                    TryRaycastNearestValid(physicsRay.origin, toCheck / dist, dist - 0.05f, cc, ctrl, onBoat,
                                        physicsFrame, renderFrame, includeItems: true, ignoreItem: topHit.Item, out _);
                                if (!blocked)
                                {
                                    seatPoint = topHit.Point;
                                    seatItem = topHit.Item;
                                    return true;
                                }
                            }
                        }
                    }
                }
            }

            if (TryRaycastNearestValid(ctrl.position + up * 0.15f, -up,
                    Mathf.Max(0.8f, Vector3.Dot(ctrl.position - feetWorld, up) + 0.55f),
                    cc, ctrl, onBoat, physicsFrame, renderFrame, includeItems: true, ignoreItem: null, out SeatHit underHit) &&
                HasSeatedHeadroom(underHit.Point, up, cc, ctrl, onBoat, physicsFrame, renderFrame))
            {
                seatPoint = underHit.Point;
                seatItem = underHit.Item;
                return true;
            }

            return false;
        }

        private static bool ValidateCandidate(
            Vector3 candidate,
            Vector3 feetWorld,
            Vector3 up,
            CharacterController cc,
            Transform ctrl,
            bool onBoat,
            Transform physicsFrame,
            Transform renderFrame)
        {
            float relY = Vector3.Dot(candidate - feetWorld, up);
            if (relY < -MaxSeatDown || relY > MaxSeatUp) return false;
            return HasSeatedHeadroom(candidate, up, cc, ctrl, onBoat, physicsFrame, renderFrame);
        }

        private static void ProbeSurroundings(
            Vector3 seatPoint,
            Vector3 lookHoriz,
            Vector3 up,
            CharacterController cc,
            Transform ctrl,
            bool onBoat,
            Transform physicsFrame,
            Transform renderFrame,
            ShipItem seatItem,
            out bool dropForward,
            out bool dropBack,
            out bool wallForward,
            out bool wallBack)
        {
            float floorY = Vector3.Dot(seatPoint, up);

            dropForward = !TryRaycastNearestValid(seatPoint + lookHoriz * LedgeProbeDist + up * 0.15f, -up, 1.25f,
                              cc, ctrl, onBoat, physicsFrame, renderFrame, includeItems: true, ignoreItem: null, out SeatHit fwdFloor) ||
                          Vector3.Dot(fwdFloor.Point, up) < floorY - LedgeDropThreshold;

            dropBack = !TryRaycastNearestValid(seatPoint - lookHoriz * LedgeProbeDist + up * 0.15f, -up, 1.25f,
                           cc, ctrl, onBoat, physicsFrame, renderFrame, includeItems: true, ignoreItem: null, out SeatHit backFloor) ||
                       Vector3.Dot(backFloor.Point, up) < floorY - LedgeDropThreshold;

            Vector3 wallOrigin = seatPoint + up * 0.40f;
            wallForward = TrySphereCastBlocked(wallOrigin, 0.12f, lookHoriz, WallProbeDist, cc, ctrl, onBoat,
                physicsFrame, renderFrame, includeItems: true, ignoreItem: seatItem);
            wallBack = TrySphereCastBlocked(wallOrigin, 0.12f, -lookHoriz, WallProbeDist, cc, ctrl, onBoat,
                physicsFrame, renderFrame, includeItems: true, ignoreItem: seatItem);
        }

        private static bool HasSeatedHeadroom(
            Vector3 seatPoint,
            Vector3 up,
            CharacterController cc,
            Transform ctrl,
            bool onBoat,
            Transform physicsFrame,
            Transform renderFrame)
        {
            return !TrySphereCastBlocked(seatPoint + up * 0.22f, 0.16f, up, 0.65f, cc, ctrl, onBoat,
                physicsFrame, renderFrame, includeItems: false, ignoreItem: null);
        }

        private static bool HasStandingHeadroom(
            Vector3 floorPoint,
            CharacterController cc,
            Transform ctrl,
            bool onBoat,
            Transform physicsFrame)
        {
            Vector3 up = (!onBoat || physicsFrame == null) ? Vector3.up : physicsFrame.up;
            float need = Mathf.Clamp(cc.height * (ctrl != null ? ctrl.lossyScale.y : 1f) - 0.30f, 0.8f, 1.6f);
            return !TrySphereCastBlocked(floorPoint + up * 0.25f, 0.16f, up, need, cc, ctrl, onBoat,
                physicsFrame, null, includeItems: false, ignoreItem: null);
        }

        private static ShipItem ResolveShipItem(Collider col)
        {
            if (col == null) return null;
            ShipItem item = col.GetComponentInParent<ShipItem>();
            if (item != null) return item;
            ItemRigidbody irb = col.GetComponentInParent<ItemRigidbody>();
            return irb != null ? irb.GetShipItem() : null;
        }

        private static bool IsSittableItem(ShipItem item, bool onBoat, Transform physicsFrame, Transform renderFrame)
        {
            if (item == null || !item.gameObject.activeInHierarchy || item.held != null) return false;
            int layer = item.gameObject.layer;
            if (layer == 2 || layer == 5 || layer == 26) return false;
            if (ItemSync.Instance != null && ItemSync.Instance.HeldByRemotePlayer(item)) return false;
            ItemRigidbody irb = item.itemRigidbodyC;
            if (irb != null && (irb.inStove || irb.GetCurrentInventorySlot() != null || irb.GetCurrentBox() != null)) return false;
            if (onBoat)
                return item.currentActualBoat == renderFrame ||
                       (physicsFrame != null && item.currentWalkCol == physicsFrame);
            return item.currentActualBoat == null;
        }

        private static bool IsValidPhysicsHit(
            Collider col,
            CharacterController cc,
            Transform ctrl,
            bool onBoat,
            Transform physicsFrame,
            Transform renderFrame,
            bool includeItems,
            ShipItem ignoreItem,
            out ShipItem item)
        {
            item = null;
            if (col == null || col.isTrigger) return false;
            if (ReferenceEquals(col, cc)) return false;
            if (ctrl != null && col.transform.IsChildOf(ctrl)) return false;
            if (col.GetComponentInParent<PlayerEmbarkerNew>() != null) return false;

            item = ResolveShipItem(col);
            if (item != null)
            {
                if (!includeItems || ReferenceEquals(item, ignoreItem)) return false;
                return IsSittableItem(item, onBoat, physicsFrame, renderFrame);
            }

            if (col.gameObject.layer == 2) return false;
            if (col.GetComponentInParent<GoPointerButton>() != null) return false;
            if (onBoat)
                return physicsFrame != null && col.transform.IsChildOf(physicsFrame);
            return col.gameObject.layer != 8 && !IsBoatTagged(col.transform);
        }

        private static bool IsValidVisualItemHit(
            Collider col,
            CharacterController cc,
            Transform ctrl,
            bool onBoat,
            Transform physicsFrame,
            Transform renderFrame,
            ShipItem ignoreItem,
            out ShipItem item)
        {
            item = null;
            if (col == null) return false;
            if (ReferenceEquals(col, cc)) return false;
            if (ctrl != null && col.transform.IsChildOf(ctrl)) return false;
            if (col.GetComponentInParent<PlayerEmbarkerNew>() != null) return false;

            item = col.GetComponentInParent<ShipItem>();
            if (item == null || ReferenceEquals(item, ignoreItem)) return false;
            return IsSittableItem(item, onBoat, physicsFrame, renderFrame);
        }

        private static bool IsBoatTagged(Transform t)
        {
            while (t != null)
            {
                if (t.CompareTag("Boat") || t.CompareTag("WalkColBoat")) return true;
                t = t.parent;
            }
            return false;
        }

        private static void ToRenderRay(
            Vector3 physicsOrigin,
            Vector3 physicsDir,
            bool onBoat,
            Transform physicsFrame,
            Transform renderFrame,
            out Vector3 renderOrigin,
            out Vector3 renderDir)
        {
            if (onBoat && physicsFrame != null && renderFrame != null)
            {
                renderOrigin = renderFrame.TransformPoint(physicsFrame.InverseTransformPoint(physicsOrigin));
                renderDir = renderFrame.TransformDirection(physicsFrame.InverseTransformDirection(physicsDir)).normalized;
            }
            else
            {
                renderOrigin = physicsOrigin;
                renderDir = physicsDir.normalized;
            }
        }

        private static bool TryRaycastNearestValid(
            Vector3 physicsOrigin,
            Vector3 physicsDir,
            float maxDistance,
            CharacterController cc,
            Transform ctrl,
            bool onBoat,
            Transform physicsFrame,
            Transform renderFrame,
            bool includeItems,
            ShipItem ignoreItem,
            out SeatHit best)
        {
            best = default(SeatHit);
            if (maxDistance <= 0.001f || physicsDir.sqrMagnitude < 1e-6f) return false;

            Vector3 dir = physicsDir.normalized;
            int physicsMask = includeItems ? (SeatMask | (1 << 2)) : SeatMask;
            float bestDist = float.MaxValue;
            bool found = false;

            int count = Physics.RaycastNonAlloc(physicsOrigin, dir, ProbeHits, maxDistance, physicsMask, QueryTriggerInteraction.Ignore);
            RaycastHit[] pHits = count >= ProbeHits.Length
                ? Physics.RaycastAll(physicsOrigin, dir, maxDistance, physicsMask, QueryTriggerInteraction.Ignore)
                : ProbeHits;
            if (pHits != ProbeHits) count = pHits != null ? pHits.Length : 0;
            for (int i = 0; i < count; i++)
            {
                if (!IsValidPhysicsHit(pHits[i].collider, cc, ctrl, onBoat, physicsFrame, renderFrame,
                        includeItems, ignoreItem, out ShipItem hitItem))
                    continue;
                if (pHits[i].distance < bestDist)
                {
                    bestDist = pHits[i].distance;
                    best = new SeatHit
                    {
                        Point = pHits[i].point,
                        Normal = pHits[i].normal,
                        Distance = pHits[i].distance,
                        Item = hitItem,
                    };
                    found = true;
                }
            }

            if (includeItems)
            {
                ToRenderRay(physicsOrigin, dir, onBoat, physicsFrame, renderFrame, out Vector3 renderOrigin, out Vector3 renderDir);
                int tCount = Physics.RaycastNonAlloc(renderOrigin, renderDir, ProbeHits, maxDistance, SeatMask, QueryTriggerInteraction.Collide);
                RaycastHit[] tHits = tCount >= ProbeHits.Length
                    ? Physics.RaycastAll(renderOrigin, renderDir, maxDistance, SeatMask, QueryTriggerInteraction.Collide)
                    : ProbeHits;
                if (tHits != ProbeHits) tCount = tHits != null ? tHits.Length : 0;
                for (int i = 0; i < tCount; i++)
                {
                    if (!IsValidVisualItemHit(tHits[i].collider, cc, ctrl, onBoat, physicsFrame, renderFrame,
                            ignoreItem, out ShipItem hitItem))
                        continue;
                    if (tHits[i].distance < bestDist)
                    {
                        bestDist = tHits[i].distance;
                        Vector3 pt = tHits[i].point;
                        Vector3 nrm = tHits[i].normal;
                        if (onBoat && physicsFrame != null && renderFrame != null)
                        {
                            pt = physicsFrame.TransformPoint(renderFrame.InverseTransformPoint(pt));
                            nrm = physicsFrame.TransformDirection(renderFrame.InverseTransformDirection(nrm)).normalized;
                        }
                        best = new SeatHit
                        {
                            Point = pt,
                            Normal = nrm,
                            Distance = tHits[i].distance,
                            Item = hitItem,
                        };
                        found = true;
                    }
                }
            }

            return found;
        }

        private static bool TrySphereCastBlocked(
            Vector3 physicsOrigin,
            float radius,
            Vector3 physicsDir,
            float maxDistance,
            CharacterController cc,
            Transform ctrl,
            bool onBoat,
            Transform physicsFrame,
            Transform renderFrame,
            bool includeItems,
            ShipItem ignoreItem)
        {
            if (maxDistance <= 0.001f || physicsDir.sqrMagnitude < 1e-6f) return false;

            Vector3 dir = physicsDir.normalized;
            int physicsMask = includeItems ? (SeatMask | (1 << 2)) : SeatMask;
            int count = Physics.SphereCastNonAlloc(physicsOrigin, radius, dir, ProbeHits, maxDistance, physicsMask, QueryTriggerInteraction.Ignore);
            RaycastHit[] pHits = count >= ProbeHits.Length
                ? Physics.SphereCastAll(physicsOrigin, radius, dir, maxDistance, physicsMask, QueryTriggerInteraction.Ignore)
                : ProbeHits;
            if (pHits != ProbeHits) count = pHits != null ? pHits.Length : 0;
            for (int i = 0; i < count; i++)
            {
                if (IsValidPhysicsHit(pHits[i].collider, cc, ctrl, onBoat, physicsFrame, renderFrame,
                        includeItems, ignoreItem, out _))
                    return true;
            }

            if (includeItems)
            {
                ToRenderRay(physicsOrigin, dir, onBoat, physicsFrame, renderFrame, out Vector3 renderOrigin, out Vector3 renderDir);
                int tCount = Physics.SphereCastNonAlloc(renderOrigin, radius, renderDir, ProbeHits, maxDistance, SeatMask, QueryTriggerInteraction.Collide);
                RaycastHit[] tHits = tCount >= ProbeHits.Length
                    ? Physics.SphereCastAll(renderOrigin, radius, renderDir, maxDistance, SeatMask, QueryTriggerInteraction.Collide)
                    : ProbeHits;
                if (tHits != ProbeHits) tCount = tHits != null ? tHits.Length : 0;
                for (int i = 0; i < tCount; i++)
                {
                    if (IsValidVisualItemHit(tHits[i].collider, cc, ctrl, onBoat, physicsFrame, renderFrame,
                            ignoreItem, out _))
                        return true;
                }
            }

            return false;
        }
    }

    /// <summary>
    /// Harmony prefix overriding <see cref="PlayerCrouching.Update"/> so the local camera lowers
    /// cleanly to full seated eye height without fighting vanilla's standing/crouch lerp.
    /// </summary>
    public static class PlayerSitPatches
    {
        private static readonly AccessTools.FieldRef<PlayerCrouching, bool> RefCrouching = InitSitFieldRef<PlayerCrouching, bool>("crouching");
        private static readonly AccessTools.FieldRef<PlayerCrouching, float> RefInitialHeight = InitSitFieldRef<PlayerCrouching, float>("initialHeight");
        private static readonly AccessTools.FieldRef<PlayerCrouching, float> RefCurrentHeadHeight = InitSitFieldRef<PlayerCrouching, float>("currentHeadHeight");
        private static readonly AccessTools.FieldRef<OVRPlayerController, Vector3> RefMoveThrottle = InitSitFieldRef<OVRPlayerController, Vector3>("MoveThrottle");

        private static AccessTools.FieldRef<T, TField> InitSitFieldRef<T, TField>(string name)
        {
            try { return AccessTools.FieldRefAccess<T, TField>(name); }
            catch { return null; }
        }

        private static readonly FieldInfo FieldCrouching = AccessTools.Field(typeof(PlayerCrouching), "crouching");
        private static readonly FieldInfo FieldInitialHeight = AccessTools.Field(typeof(PlayerCrouching), "initialHeight");
        private static readonly FieldInfo FieldCurrentHeadHeight = AccessTools.Field(typeof(PlayerCrouching), "currentHeadHeight");
        private static readonly FieldInfo FieldMoveThrottle = AccessTools.Field(typeof(OVRPlayerController), "MoveThrottle");

        private static readonly object BoxedFalse = false;
        private static readonly object BoxedZero = Vector3.zero;
        private static CoopLog.Repeat _patchErrors;

        public static void Apply(Harmony harmony)
        {
            try
            {
                var hooks = new PatchHookCatalog();
                hooks.Install(typeof(PlayerCrouching), "Update", Type.EmptyTypes, m => harmony.Patch(m,
                    prefix: Callback(nameof(PreCrouchUpdate))));
                PatchHealth.Report("Player sit", hooks);
                Plugin.Logger?.LogInfo("[PlayerSitPatches] role=initializing " + hooks.Detail);
            }
            catch (Exception e)
            {
                PatchHealth.Set("Player sit", PatchHealthState.Failed, e.Message);
                Plugin.Logger?.LogWarning("[PlayerSitPatches] Apply failed: " + e);
            }
        }

        internal static void ClearMoveThrottle()
        {
            try
            {
                if (Refs.ovrController != null)
                {
                    if (RefMoveThrottle != null) RefMoveThrottle(Refs.ovrController) = Vector3.zero;
                    else if (FieldMoveThrottle != null) FieldMoveThrottle.SetValue(Refs.ovrController, BoxedZero);
                }
            }
            catch (Exception e)
            {
                Plugin.Logger?.ReportError("[PlayerSitPatches] ClearMoveThrottle failed", e, ref _patchErrors);
            }
        }

        private static HarmonyMethod Callback(string name)
            => new HarmonyMethod(typeof(PlayerSitPatches).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic));

        private static bool PreCrouchUpdate(PlayerCrouching __instance)
        {
            try
            {
                var sit = PlayerSit.Instance;
                if (sit == null || __instance == null) return true;

                if (!sit.Sitting)
                {
                    if (Time.frameCount == sit.IgnoreCrouchFrame)
                    {
                        if (RefCrouching != null) RefCrouching(__instance) = false;
                        else if (FieldCrouching != null) FieldCrouching.SetValue(__instance, BoxedFalse);
                        return false;
                    }
                    return true;
                }

                if ((RefCrouching == null && FieldCrouching == null) ||
                    (RefInitialHeight == null && FieldInitialHeight == null) ||
                    (RefCurrentHeadHeight == null && FieldCurrentHeadHeight == null))
                    return true;

                if (RefCrouching != null) RefCrouching(__instance) = false;
                else FieldCrouching.SetValue(__instance, BoxedFalse);
                float initH = RefInitialHeight != null ? RefInitialHeight(__instance) : (float)FieldInitialHeight.GetValue(__instance);
                float cur = __instance.GetCurrentHeadHeight();
                float target = sit.Leaning
                    ? SitGeometry.ComputeLeanHeadHeight(initH, sit.Lean)
                    : SitGeometry.ComputeSeatedHeadHeight(initH, sit.FeetOffset, sit.OnLedge);
                float nextH = Mathf.Lerp(cur, target, Time.deltaTime * 10f);
                if (RefCurrentHeadHeight != null) RefCurrentHeadHeight(__instance) = nextH;
                else FieldCurrentHeadHeight.SetValue(__instance, nextH);
                return false;
            }
            catch (Exception e)
            {
                Plugin.Logger?.ReportError("[PlayerSitPatches] PreCrouchUpdate failed", e, ref _patchErrors);
                return true;
            }
        }
    }
}
