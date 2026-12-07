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

        private const float MaxSeatReach = 3.8f;
        private const float MaxLeanReach = 2.4f;
        private const float MaxSeatUp = 1.45f;
        private const float MaxSeatDown = 1.65f;
        private const float StandMoveHoldSecs = 0.22f;
        private const float SitGlideSec = 0.25f;
        private const float EdgePullback = 0.08f;
        private const float LedgeProbeDist = 0.40f;
        private const float LedgeDropThreshold = 0.22f;
        private const float WallProbeDist = 0.42f;
        private const float MaxReturnDistSqr = 30.25f;
        private const float MaxSeatItemDriftSqr = 0.1225f;
        private const float NearbyBoatSearchRadiusSqr = 45f * 45f;
        private const int MaxCandidateFrames = 16;

        private struct SeatHit
        {
            public Vector3 Point;
            public Vector3 Normal;
            public float Distance;
            public ShipItem Item;
        }

        private struct CandidateFrame
        {
            public bool OnBoat;
            public Transform PhysicsFrame;
            public Transform RenderFrame;
        }

        private static readonly RaycastHit[] ProbeHits = new RaycastHit[128];
        private static readonly CandidateFrame[] CandidateFrames = new CandidateFrame[MaxCandidateFrames];
        private static readonly bool[] CandidateHasSeat = new bool[MaxCandidateFrames];
        private static readonly float[] CandidateLookDist = new float[MaxCandidateFrames];
        private static readonly float[] CandidateBlockerDist = new float[MaxCandidateFrames];
        private static readonly Vector3[] CandidateSeatPoints = new Vector3[MaxCandidateFrames];
        private static readonly ShipItem[] CandidateSeatItems = new ShipItem[MaxCandidateFrames];

        private static readonly float[] StandReturnRadii = { 0.55f, 0.95f };
        private static readonly object BoxedStandFrameDelay = 2;

        private static readonly FieldInfo FieldCurrentBoat = AccessTools.Field(typeof(PlayerEmbarkerNew), "currentBoat");
        private static readonly FieldInfo FieldCurrentSmallCol = AccessTools.Field(typeof(PlayerEmbarkerNew), "currentSmallCol");
        private static readonly FieldInfo FieldFrameDelay = AccessTools.Field(typeof(PlayerEmbarkerNew), "frameDelay");
        private static readonly MethodInfo MethodTeleportToWalkCol = AccessTools.Method(typeof(PlayerEmbarkerNew), "TeleportToWalkCol", Type.EmptyTypes);
        private static readonly MethodInfo MethodPlayerEmbark = AccessTools.Method(typeof(PlayerEmbarkerNew), "PlayerEmbark", Type.EmptyTypes);
        private static readonly MethodInfo MethodPlayerDisembark = AccessTools.Method(typeof(PlayerEmbarkerNew), "PlayerDisembark", Type.EmptyTypes);
        private static bool CanUseEmbarkerMethods =>
            FieldCurrentBoat != null && MethodTeleportToWalkCol != null &&
            MethodPlayerEmbark != null && MethodPlayerDisembark != null;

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

        /// <summary>Attempt to sit at the looked-at surface or item across shore/boats (or directly underfoot as fallback).</summary>
        public bool TrySit(bool fromExistingPose = false)
        {
            if (Sitting && !Leaning) return true;
            if (!CanEnterPoseNow(fromExistingPose)) return false;

            CharacterController cc = Refs.charController;
            Transform ctrl = cc.transform;
            FeetOffset = MeasureFeetOffset(cc, ctrl);

            bool curOnBoat = TryResolveFrame(ctrl, out Transform curPhysicsFrame, out Transform curRenderFrame);
            Vector3 curUp = curOnBoat && curPhysicsFrame != null ? curPhysicsFrame.up : Vector3.up;
            Ray renderRay = GetRenderGazeRay(ctrl, curUp, curOnBoat, curPhysicsFrame, curRenderFrame, out Vector3 fallbackFwdRender);
            Vector3 curFeetPhysics = ctrl.position - curUp * FeetOffset;
            Vector3 feetRenderWorld = (curOnBoat && curPhysicsFrame != null && curRenderFrame != null)
                ? curRenderFrame.TransformPoint(curPhysicsFrame.InverseTransformPoint(curFeetPhysics))
                : curFeetPhysics;

            PlayerEmbarkerNew emb = Embarker();
            int frameCount = CollectCandidateFrames(
                emb, renderRay.origin, curOnBoat, curPhysicsFrame, curRenderFrame);

            for (int i = 0; i < frameCount; i++)
            {
                CandidateFrame cf = CandidateFrames[i];
                MapRayAndFeetToFrame(renderRay, feetRenderWorld, fallbackFwdRender,
                    cf.OnBoat, cf.PhysicsFrame, cf.RenderFrame,
                    out Ray frameRay, out Vector3 frameFeet, out Vector3 frameUp, out _);

                CandidateHasSeat[i] = ProbeGazeSeatInFrame(
                    frameRay, frameFeet, frameUp, cc, ctrl, cf.OnBoat, cf.PhysicsFrame, cf.RenderFrame,
                    out CandidateSeatPoints[i], out CandidateSeatItems[i],
                    out CandidateLookDist[i], out CandidateBlockerDist[i]);
            }

            int chosen = SitGeometry.ChooseBestCrossFrameCandidate(
                frameCount, CandidateHasSeat, CandidateLookDist, CandidateBlockerDist);

            bool targetOnBoat = false;
            Transform targetPhysicsFrame = null;
            Transform targetRenderFrame = null;
            Vector3 seatPoint = default(Vector3);
            ShipItem seatItem = null;
            if (chosen >= 0)
            {
                CandidateFrame target = CandidateFrames[chosen];
                targetOnBoat = target.OnBoat;
                targetPhysicsFrame = target.PhysicsFrame;
                targetRenderFrame = target.RenderFrame;
                seatPoint = CandidateSeatPoints[chosen];
                seatItem = CandidateSeatItems[chosen];
                ClearCandidateScratch(frameCount);
            }
            else
            {
                ClearCandidateScratch(frameCount);
                if (TryRaycastNearestValid(ctrl.position + curUp * 0.15f, -curUp,
                        Mathf.Max(0.8f, Vector3.Dot(ctrl.position - curFeetPhysics, curUp) + 0.55f),
                        cc, ctrl, curOnBoat, curPhysicsFrame, curRenderFrame,
                        includeItems: true, ignoreItem: null, out SeatHit underHit) &&
                    HasSeatedHeadroom(underHit.Point, curUp, cc, ctrl, curOnBoat, curPhysicsFrame, curRenderFrame))
                {
                    targetOnBoat = curOnBoat;
                    targetPhysicsFrame = curPhysicsFrame;
                    targetRenderFrame = curRenderFrame;
                    seatPoint = underHit.Point;
                    seatItem = underHit.Item;
                }
                else
                {
                    return false;
                }
            }

            MapRayAndFeetToFrame(renderRay, feetRenderWorld, fallbackFwdRender,
                targetOnBoat, targetPhysicsFrame, targetRenderFrame,
                out _, out _, out Vector3 targetUp, out Vector3 targetLookHoriz);

            ProbeSurroundings(seatPoint, targetLookHoriz, targetUp, cc, ctrl, targetOnBoat,
                targetPhysicsFrame, targetRenderFrame, seatItem,
                out bool dropForward, out bool dropBack, out bool wallForward, out bool wallBack);

            SitGeometry.ChooseSeatFacing(dropForward, dropBack, wallForward, wallBack, out bool flipToBack, out bool onLedge);
            Vector3 seatForward = flipToBack ? -targetLookHoriz : targetLookHoriz;

            if (onLedge)
            {
                Vector3 pullbackOrigin = seatPoint - seatForward * EdgePullback + targetUp * 0.15f;
                if (TryRaycastNearestValid(pullbackOrigin, -targetUp, 0.35f, cc, ctrl, targetOnBoat,
                        targetPhysicsFrame, targetRenderFrame, includeItems: true, ignoreItem: null, out SeatHit pullHit))
                {
                    float floorY = Vector3.Dot(seatPoint, targetUp);
                    float pullY = Vector3.Dot(pullHit.Point, targetUp);
                    if (Mathf.Abs(pullY - floorY) <= 0.08f &&
                        HasSeatedHeadroom(pullHit.Point, targetUp, cc, ctrl, targetOnBoat, targetPhysicsFrame, targetRenderFrame))
                    {
                        seatPoint = pullHit.Point;
                        if (pullHit.Item != null) seatItem = pullHit.Item;
                    }
                }
            }

            bool frameChanged = (targetOnBoat != curOnBoat) ||
                                (targetOnBoat && !ReferenceEquals(targetRenderFrame, curRenderFrame));
            Vector3 customStandReturn = default(Vector3);
            if (frameChanged)
            {
                customStandReturn = ComputeSafeStandReturnInTargetFrame(
                    seatPoint, seatForward, targetUp, cc, ctrl, targetOnBoat, targetPhysicsFrame, targetRenderFrame);
                if (!TrySwitchFrame(emb, curOnBoat, curPhysicsFrame, curRenderFrame,
                        targetOnBoat, targetPhysicsFrame, targetRenderFrame,
                        seatPoint, customStandReturn, cc, ctrl,
                        wasSitting: fromExistingPose && Sitting))
                    return false;
            }

            BeginPoseAnchor(ctrl, seatPoint + targetUp * FeetOffset, seatForward, targetOnBoat,
                targetPhysicsFrame, targetRenderFrame, seatItem, flipToBack ? 180f : 0f, onLedge,
                SitGeometry.LeanMode.None,
                preserveStandReturn: !frameChanged && fromExistingPose && Sitting,
                overrideStandReturn: frameChanged,
                customStandReturn: customStandReturn);

            Plugin.Logger?.LogInfo("[PlayerSit] sat down (onLedge=" + OnLedge + ", flip=" + flipToBack +
                                  ", world=" + _anchorIsWorld + ", switched=" + frameChanged +
                                  ", item=" + (seatItem != null ? seatItem.name : "none") + ")");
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
            bool preserveStandReturn = false,
            bool overrideStandReturn = false,
            Vector3 customStandReturn = default(Vector3))
        {
            bool keepReturn = !overrideStandReturn && preserveStandReturn && _hasStandReturn &&
                              _anchorIsWorld == !(onBoat && physicsFrame != null) &&
                              (!onBoat || ReferenceEquals(_anchorParent, physicsFrame));
            if (onBoat && physicsFrame != null)
            {
                _anchorIsWorld = false;
                _anchorParent = physicsFrame;
                if (overrideStandReturn) _standReturnLocalPos = physicsFrame.InverseTransformPoint(customStandReturn);
                else if (!keepReturn) _standReturnLocalPos = ctrl.localPosition;
                _glideStartLocal = ctrl.localPosition;
                _anchorLocalPos = physicsFrame.InverseTransformPoint(targetCtrlPos);
                _seatForwardLocal = ProjectHorizontal(physicsFrame.InverseTransformDirection(seatForward), Vector3.up).normalized;
                if (_seatForwardLocal.sqrMagnitude < 1e-4f) _seatForwardLocal = Vector3.forward;
            }
            else
            {
                _anchorIsWorld = true;
                _anchorParent = null;
                if (overrideStandReturn) _standReturnRealPos = CoordSpace.LocalToReal(customStandReturn);
                else if (!keepReturn) _standReturnRealPos = CoordSpace.LocalToReal(ctrl.position);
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
            bool wasGlideIncomplete = _glideT < 0.95f;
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
                        bool needReturn = wasLedge || wasOnItem || wasLean || wasGlideIncomplete ||
                                          !HasStandingHeadroom(curFeet, cc, ctrl, !wasWorld, parent);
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
                        var emb = Embarker();
                        if (emb != null && emb.playerObserver != null)
                        {
                            if (!wasWorld && emb.playerObserver.parent == GameState.currentBoat)
                            {
                                emb.playerObserver.localPosition = ctrl.localPosition;
                                try { FieldFrameDelay?.SetValue(emb, BoxedStandFrameDelay); }
                                catch { }
                            }
                            else if (wasWorld)
                            {
                                emb.playerObserver.position = ctrl.position;
                            }
                            Physics.SyncTransforms();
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
            if (!Runtime.CoopKeybinds.SuppressGameplayInput)
            {
                KeyCode key = Plugin.Cfg.SitKey.Value;
                if (key != KeyCode.None && Input.GetKeyDown(key) && EmoteAllowed())
                {
                    Toggle();
                    toggled = true;
                }
                KeyCode leanKey = Plugin.Cfg.LeanKey.Value;
                if (!toggled && leanKey != KeyCode.None && Input.GetKeyDown(leanKey) && EmoteAllowed())
                    ToggleLean();
            }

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
                             !Runtime.CoopKeybinds.SuppressGameplayInput &&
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
        public void Clear()
        {
            ClearCandidateScratch(MaxCandidateFrames);
            StandUp(restorePosition: CanRestoreStandPosition());
        }

        private static void ClearCandidateScratch(int count)
        {
            int limit = Mathf.Min(count, MaxCandidateFrames);
            for (int i = 0; i < limit; i++)
            {
                CandidateFrames[i] = default(CandidateFrame);
                CandidateSeatItems[i] = null;
            }
        }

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

        private static Ray GetRenderGazeRay(
            Transform ctrl,
            Vector3 curUp,
            bool curOnBoat,
            Transform curPhysicsFrame,
            Transform curRenderFrame,
            out Vector3 fallbackForwardRender)
        {
            fallbackForwardRender = (curOnBoat && curPhysicsFrame != null && curRenderFrame != null)
                ? curRenderFrame.TransformDirection(curPhysicsFrame.InverseTransformDirection(ctrl.forward)).normalized
                : ctrl.forward.normalized;
            if (fallbackForwardRender.sqrMagnitude < 1e-4f) fallbackForwardRender = Vector3.forward;

            Camera cam = CoopBehaviour.Instance?.Players?.PickRenderCamera();
            if (cam != null)
                return new Ray(cam.transform.position, cam.transform.forward);

            Vector3 renderOrigin = (curOnBoat && curPhysicsFrame != null && curRenderFrame != null)
                ? curRenderFrame.TransformPoint(curPhysicsFrame.InverseTransformPoint(ctrl.position + curUp * 0.8f))
                : (ctrl.position + Vector3.up * 0.8f);
            return new Ray(renderOrigin, fallbackForwardRender);
        }

        private static void MapRayAndFeetToFrame(
            Ray renderRay,
            Vector3 feetRenderWorld,
            Vector3 fallbackForwardRender,
            bool onBoat,
            Transform physicsFrame,
            Transform renderFrame,
            out Ray frameRay,
            out Vector3 frameFeet,
            out Vector3 frameUp,
            out Vector3 lookHoriz)
        {
            if (onBoat && renderFrame != null && physicsFrame != null)
            {
                frameRay = new Ray(
                    physicsFrame.TransformPoint(renderFrame.InverseTransformPoint(renderRay.origin)),
                    physicsFrame.TransformDirection(renderFrame.InverseTransformDirection(renderRay.direction)).normalized);
                frameFeet = physicsFrame.TransformPoint(renderFrame.InverseTransformPoint(feetRenderWorld));
                frameUp = physicsFrame.up;
                Vector3 frameFallback = physicsFrame.TransformDirection(renderFrame.InverseTransformDirection(fallbackForwardRender));
                lookHoriz = ProjectHorizontal(frameRay.direction, frameUp);
                if (lookHoriz.sqrMagnitude < 1e-4f)
                    lookHoriz = ProjectHorizontal(frameFallback, frameUp);
                if (lookHoriz.sqrMagnitude < 1e-4f)
                    lookHoriz = ProjectHorizontal(physicsFrame.forward, frameUp);
            }
            else
            {
                frameRay = new Ray(renderRay.origin, renderRay.direction.normalized);
                frameFeet = feetRenderWorld;
                frameUp = Vector3.up;
                lookHoriz = ProjectHorizontal(frameRay.direction, frameUp);
                if (lookHoriz.sqrMagnitude < 1e-4f)
                    lookHoriz = ProjectHorizontal(fallbackForwardRender, frameUp);
            }
            if (lookHoriz.sqrMagnitude < 1e-4f) lookHoriz = Vector3.forward;
            else lookHoriz = lookHoriz.normalized;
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
            Ray renderRay = GetRenderGazeRay(ctrl, up, onBoat, physicsFrame, renderFrame, out Vector3 fallbackFwd);
            MapRayAndFeetToFrame(renderRay, Vector3.zero, fallbackFwd, onBoat, physicsFrame, renderFrame,
                out physicsRay, out _, out _, out lookHoriz);
        }

        private static int CollectCandidateFrames(
            PlayerEmbarkerNew emb,
            Vector3 eyeRenderWorld,
            bool curOnBoat,
            Transform curPhysicsFrame,
            Transform curRenderFrame)
        {
            int count = 0;
            CandidateFrames[count++] = new CandidateFrame
            {
                OnBoat = curOnBoat,
                PhysicsFrame = curPhysicsFrame,
                RenderFrame = curRenderFrame,
            };

            if (emb == null || emb.playerObserver == null || !CanUseEmbarkerMethods)
                return count;

            if (curOnBoat && emb.shiftingWorld != null && count < MaxCandidateFrames)
            {
                CandidateFrames[count++] = new CandidateFrame
                {
                    OnBoat = false,
                    PhysicsFrame = null,
                    RenderFrame = null,
                };
            }

            var boats = BoatLocator.FindAllBoats();
            for (int i = 0; i < boats.Count && count < MaxCandidateFrames; i++)
            {
                Transform hull = boats[i];
                if (hull == null || ReferenceEquals(hull, curRenderFrame) || !hull.gameObject.activeInHierarchy)
                    continue;
                if ((hull.position - eyeRenderWorld).sqrMagnitude > NearbyBoatSearchRadiusSqr)
                    continue;
                Transform root = hull.parent;
                if (root == null || root.GetComponent<SaveableObject>() == null)
                    continue;
                BoatDamage dmg = root.GetComponent<BoatDamage>();
                if (dmg != null && dmg.sunk)
                    continue;
                Transform walk = FindWalkCopy(hull);
                if (walk == null)
                    continue;
                CandidateFrames[count++] = new CandidateFrame
                {
                    OnBoat = true,
                    PhysicsFrame = walk,
                    RenderFrame = hull,
                };
            }

            return count;
        }

        private static Transform FindWalkCopy(Transform hull)
        {
            foreach (BoatEmbarkCollider col in hull.GetComponentsInChildren<BoatEmbarkCollider>(true))
            {
                if (col != null && col.transform.parent == hull &&
                    col.walkCollider != null && col.walkCollider.gameObject.activeInHierarchy)
                    return col.walkCollider;
            }
            return null;
        }

        private static Vector3 ComputeSafeStandReturnInTargetFrame(
            Vector3 seatPoint,
            Vector3 seatForward,
            Vector3 up,
            CharacterController cc,
            Transform ctrl,
            bool onBoat,
            Transform physicsFrame,
            Transform renderFrame)
        {
            Vector3 fwd = ProjectHorizontal(seatForward, up);
            if (fwd.sqrMagnitude < 1e-4f) fwd = Vector3.forward;
            Vector3 right = Vector3.Cross(up, fwd);
            right = right.sqrMagnitude > 1e-4f ? right.normalized : Vector3.right;

            float seatY = Vector3.Dot(seatPoint, up);
            float feetOffset = MeasureFeetOffset(cc, ctrl);
            int bestSupport = -1;
            float bestAbsRelY = float.MaxValue;
            Vector3 bestPoint = Vector3.zero;

            for (int r = 0; r < StandReturnRadii.Length; r++)
            {
                float dist = StandReturnRadii[r];
                for (int i = 0; i < 4; i++)
                {
                    Vector3 dir = i == 0 ? -fwd : (i == 1 ? fwd : (i == 2 ? right : -right));
                    Vector3 probeOrigin = seatPoint + dir * dist + up * 0.40f;
                    if (!TryRaycastNearestValid(probeOrigin, -up, 1.70f, cc, ctrl, onBoat,
                            physicsFrame, renderFrame, includeItems: false, ignoreItem: null, out SeatHit hit))
                        continue;
                    if (Vector3.Dot(hit.Normal, up) < 0.65f) continue;
                    float relY = Vector3.Dot(hit.Point, up) - seatY;
                    if (relY < -1.25f || relY > 0.45f) continue;
                    if (!HasStandingHeadroom(hit.Point, cc, ctrl, onBoat, physicsFrame)) continue;

                    int support = CountFloorSupport(hit.Point, up, cc, ctrl, onBoat, physicsFrame, renderFrame);
                    float absRelY = Mathf.Abs(relY);
                    if (SitGeometry.IsBetterStandReturn(support, absRelY, bestSupport, bestAbsRelY))
                    {
                        bestSupport = support;
                        bestAbsRelY = absRelY;
                        bestPoint = hit.Point;
                    }
                }
            }

            return bestSupport >= 0 ? bestPoint + up * feetOffset : seatPoint + up * feetOffset;
        }

        private static int CountFloorSupport(
            Vector3 point,
            Vector3 up,
            CharacterController cc,
            Transform ctrl,
            bool onBoat,
            Transform physicsFrame,
            Transform renderFrame)
        {
            int count = 0;
            for (int i = 0; i < 4; i++)
            {
                Vector3 localAxis = i == 0 ? Vector3.forward : (i == 1 ? Vector3.back : (i == 2 ? Vector3.right : Vector3.left));
                Vector3 dir = ProjectHorizontal(onBoat && physicsFrame != null ? physicsFrame.TransformDirection(localAxis) : localAxis, up);
                if (dir.sqrMagnitude < 1e-4f) continue;
                if (!TryRaycastNearestValid(point + dir.normalized * 0.28f + up * 0.25f, -up, 0.55f, cc, ctrl,
                        onBoat, physicsFrame, renderFrame, includeItems: false, ignoreItem: null, out SeatHit h))
                    continue;
                if (Vector3.Dot(h.Normal, up) >= 0.65f && Mathf.Abs(Vector3.Dot(h.Point - point, up)) <= 0.12f)
                    count++;
            }
            return count;
        }

        private static bool TrySwitchFrame(
            PlayerEmbarkerNew emb,
            bool curOnBoat,
            Transform curPhysicsFrame,
            Transform curRenderFrame,
            bool targetOnBoat,
            Transform targetPhysicsFrame,
            Transform targetRenderFrame,
            Vector3 seatPointInTarget,
            Vector3 standReturnInTarget,
            CharacterController cc,
            Transform ctrl,
            bool wasSitting)
        {
            if (emb == null || emb.playerObserver == null || !CanUseEmbarkerMethods)
                return false;
            if (!targetOnBoat && emb.shiftingWorld == null)
                return false;
            if (targetOnBoat && (targetRenderFrame == null || targetPhysicsFrame == null))
                return false;

            Vector3 startRenderWorld = (curOnBoat && curPhysicsFrame != null && curRenderFrame != null)
                ? curRenderFrame.TransformPoint(curPhysicsFrame.InverseTransformPoint(ctrl.position))
                : ctrl.position;

            ReleaseCrossFrameHands();

            bool switched = false;
            cc.enabled = false;
            try
            {
                emb.playerObserver.position = startRenderWorld;
                if (targetOnBoat)
                {
                    FieldCurrentBoat.SetValue(emb, new EmbarkBoat(targetRenderFrame, targetPhysicsFrame));
                    MethodTeleportToWalkCol.Invoke(emb, null);
                    MethodPlayerEmbark.Invoke(emb, null);
                    emb.debugOutCurrentBoat = targetRenderFrame;
                    LevelToTargetFrameYaw(emb.playerObserver, ctrl, onBoat: true);
                    if (FieldCurrentSmallCol != null)
                    {
                        Vector3 seatRenderWorld = targetRenderFrame.TransformPoint(targetPhysicsFrame.InverseTransformPoint(seatPointInTarget));
                        Vector3 returnRenderWorld = targetRenderFrame.TransformPoint(targetPhysicsFrame.InverseTransformPoint(standReturnInTarget));
                        FieldCurrentSmallCol.SetValue(emb, FindContainingSmallEmbarkCollider(targetRenderFrame, seatRenderWorld, returnRenderWorld));
                    }
                    Physics.SyncTransforms();
                    switched = ctrl.parent == targetPhysicsFrame && GameState.currentBoat == targetRenderFrame;
                }
                else
                {
                    MethodPlayerDisembark.Invoke(emb, null);
                    LevelToTargetFrameYaw(emb.playerObserver, ctrl, onBoat: false);
                    FieldCurrentSmallCol?.SetValue(emb, null);
                    Physics.SyncTransforms();
                    switched = ctrl.parent != null && GameState.currentBoat == null;
                }
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[PlayerSit] cross-frame embark switch failed: " + e.Message);
                switched = false;
            }
            finally
            {
                if (!switched && !wasSitting && cc != null)
                    cc.enabled = true;
            }

            return switched;
        }

        private static void LevelToTargetFrameYaw(Transform observer, Transform ctrl, bool onBoat)
        {
            if (observer == null || ctrl == null) return;
            if (onBoat)
            {
                Vector3 localFwd = ProjectHorizontal(observer.localRotation * Vector3.forward, Vector3.up);
                if (localFwd.sqrMagnitude < 1e-4f)
                    localFwd = Vector3.forward;
                Quaternion pureYaw = Quaternion.LookRotation(localFwd.normalized, Vector3.up);
                observer.localRotation = pureYaw;
                ctrl.localRotation = pureYaw;
            }
            else
            {
                Vector3 worldFwd = ProjectHorizontal(observer.forward, Vector3.up);
                if (worldFwd.sqrMagnitude < 1e-4f)
                    worldFwd = Vector3.forward;
                Quaternion pureYaw = Quaternion.LookRotation(worldFwd.normalized, Vector3.up);
                observer.rotation = pureYaw;
                ctrl.rotation = pureYaw;
            }
        }

        private static Collider FindContainingSmallEmbarkCollider(
            Transform hull,
            Vector3 seatRenderWorld,
            Vector3 returnRenderWorld)
        {
            if (hull == null) return null;
            foreach (BoatEmbarkCollider embarkCol in hull.GetComponentsInChildren<BoatEmbarkCollider>(true))
            {
                if (embarkCol == null || embarkCol.transform.parent != hull) continue;
                Collider col = embarkCol.GetComponent<Collider>();
                if (col != null && col.CompareTag("EmbarkCol") &&
                    (col.bounds.Contains(seatRenderWorld) || col.bounds.Contains(returnRenderWorld)))
                    return col;
            }
            return null;
        }

        private static void ReleaseCrossFrameHands()
        {
            using (InteractionContext.Begin(InteractionSource.LocalInput))
            foreach (GoPointer pointer in UnityEngine.Object.FindObjectsOfType<GoPointer>())
            {
                try
                {
                    PickupableItem held = pointer.GetHeldItem();
                    if (held != null && !(held is ShipItem)) pointer.DropItem();

                    foreach (string name in new[] { "clickedButton", "stickyClickedButton" })
                    {
                        var button = ItemComponents.Read<GoPointerButton>(pointer, name);
                        if (button == null) continue;
                        button.OnUnactivate();
                        button.OnUnactivate(pointer);
                        button.Unclick();
                        button.UnStickyClick();
                        ItemComponents.Set(pointer, name, null);
                    }
                }
                catch (Exception e)
                {
                    Plugin.Logger?.LogWarning("[PlayerSit] release hands failed: " + e.Message);
                }
            }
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

        private static bool ProbeGazeSeatInFrame(
            Ray physicsRay,
            Vector3 feetWorld,
            Vector3 up,
            CharacterController cc,
            Transform ctrl,
            bool onBoat,
            Transform physicsFrame,
            Transform renderFrame,
            out Vector3 seatPoint,
            out ShipItem seatItem,
            out float lookDist,
            out float blockerDist)
        {
            seatPoint = feetWorld;
            seatItem = null;
            lookDist = float.PositiveInfinity;
            blockerDist = float.PositiveInfinity;

            if (!TryRaycastNearestValid(physicsRay.origin, physicsRay.direction, MaxSeatReach, cc, ctrl, onBoat,
                    physicsFrame, renderFrame, includeItems: true, ignoreItem: null, out SeatHit lookHit))
                return false;

            blockerDist = lookHit.Distance;
            float dotUp = Vector3.Dot(lookHit.Normal, up);
            if (dotUp >= 0.65f)
            {
                if (ValidateCandidate(lookHit.Point, feetWorld, up, cc, ctrl, onBoat, physicsFrame, renderFrame))
                {
                    seatPoint = lookHit.Point;
                    seatItem = lookHit.Item;
                    lookDist = lookHit.Distance;
                    return true;
                }
                return false;
            }

            if (dotUp >= -0.15f)
            {
                float hitRelY = Vector3.Dot(lookHit.Point - feetWorld, up);
                if (hitRelY >= -MaxSeatDown && hitRelY <= MaxSeatUp)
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
                                lookDist = lookHit.Distance;
                                return true;
                            }
                        }
                    }
                }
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

            InspectButtons(col.transform, out bool hasNonDockButton, out bool hasDockPushCol);
            bool inBoatWalkCol = onBoat && physicsFrame != null && col.transform.IsChildOf(physicsFrame);
            bool boatTagged = !onBoat && IsBoatTagged(col.transform);
            return SitGeometry.IsValidNonItemSurface(
                col.gameObject.layer, hasNonDockButton, hasDockPushCol, onBoat, inBoatWalkCol, boatTagged);
        }

        private static void InspectButtons(Transform t, out bool hasNonDockButton, out bool hasDockPushCol)
        {
            hasNonDockButton = false;
            hasDockPushCol = false;
            while (t != null)
            {
                GoPointerButton btn = t.GetComponent<GoPointerButton>();
                if (btn != null)
                {
                    if (btn is DockPushCol)
                        hasDockPushCol = true;
                    else
                    {
                        hasNonDockButton = true;
                        return;
                    }
                }
                t = t.parent;
            }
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
            const int physicsMask = SitGeometry.PhysicsSeatMask;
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
                int tCount = Physics.RaycastNonAlloc(renderOrigin, renderDir, ProbeHits, maxDistance, SitGeometry.SeatMask, QueryTriggerInteraction.Collide);
                RaycastHit[] tHits = tCount >= ProbeHits.Length
                    ? Physics.RaycastAll(renderOrigin, renderDir, maxDistance, SitGeometry.SeatMask, QueryTriggerInteraction.Collide)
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
            const int physicsMask = SitGeometry.PhysicsSeatMask;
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
                int tCount = Physics.SphereCastNonAlloc(renderOrigin, radius, renderDir, ProbeHits, maxDistance, SitGeometry.SeatMask, QueryTriggerInteraction.Collide);
                RaycastHit[] tHits = tCount >= ProbeHits.Length
                    ? Physics.SphereCastAll(renderOrigin, radius, renderDir, maxDistance, SitGeometry.SeatMask, QueryTriggerInteraction.Collide)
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
                hooks.Install(typeof(PlayerEmbarkerNew), "ObserverTriggerEnter", new[] { typeof(Collider) }, m => harmony.Patch(m,
                    prefix: Callback(nameof(PreEmbarkerTriggerEnter))));
                hooks.Install(typeof(PlayerEmbarkerNew), "OnTriggerEnter", new[] { typeof(Collider) }, m => harmony.Patch(m,
                    prefix: Callback(nameof(PreEmbarkerTriggerEnter))));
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

        private static bool PreEmbarkerTriggerEnter()
        {
            try
            {
                return PlayerSit.Instance?.Sitting != true;
            }
            catch (Exception e)
            {
                Plugin.Logger?.ReportError("[PlayerSitPatches] PreEmbarkerTriggerEnter failed", e, ref _patchErrors);
                return true;
            }
        }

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
