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
    public sealed partial class PlayerSit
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
        private static readonly AccessTools.FieldRef<GoPointer, GoPointerButton> RefStickyButton =
            CreateSitPointerFieldRef("stickyClickedButton");
        private static readonly AccessTools.FieldRef<GoPointer, GoPointerButton> RefClickedButton =
            CreateSitPointerFieldRef("clickedButton");

        private static AccessTools.FieldRef<GoPointer, GoPointerButton> CreateSitPointerFieldRef(string fieldName)
        {
            try { return AccessTools.FieldRefAccess<GoPointer, GoPointerButton>(fieldName); }
            catch { return null; }
        }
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
        private GoPointer _pointer;
        private float _pointerRetryAt;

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
                   coop?.Dedicated?.DirectTeleportPoseBlocked!=true &&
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
            ReleaseStickyPointerButtons();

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
            var postStandEmb = Embarker();
            if (postStandEmb != null)
            {
                if (LocalEmbark.TryGetFrame(out Transform standHull, out Transform standWalk))
                    PlayerEmbarkGuard.SyncAfterScriptedEmbark(postStandEmb, standHull, standWalk);
                else
                    PlayerEmbarkGuard.SyncAfterScriptedDisembark(postStandEmb);
            }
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
            var coop = CoopBehaviour.Instance;
            // Space is read directly below, outside the patched GameInput API.
            // Keep tracking the seat while the observer owns the keys, including on exit.
            bool poseInput = coop?.AdminObservationInputBlocked != true && !Runtime.CoopKeybinds.SuppressGameplayInput;
            bool toggled = false;
            if (poseInput)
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
                             !coop.MenuTypingText &&
                             poseInput &&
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
                if (moving && !IsPointerHoldingControl())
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

        private GoPointer ResolvePointer()
        {
            if (_pointer != null) return _pointer;
            if (Time.unscaledTime < _pointerRetryAt) return null;
            _pointerRetryAt = Time.unscaledTime + 1f;
            try { _pointer = UnityEngine.Object.FindObjectOfType<GoPointer>(); }
            catch { _pointer = null; }
            return _pointer;
        }

        private static bool HasActivePointerButton(GoPointer pointer)
        {
            if (pointer == null) return false;
            try
            {
                GoPointerButton sticky = RefStickyButton != null ? RefStickyButton(pointer) : null;
                if (sticky != null) return true;
                GoPointerButton clicked = RefClickedButton != null ? RefClickedButton(pointer) : null;
                return clicked != null && clicked.IsCliked();
            }
            catch { return false; }
        }

        private bool IsPointerHoldingControl()
        {
            if (HelmVRCompat.TryGetHands(out GoPointer vrLeft, out GoPointer vrRight))
                return HasActivePointerButton(vrRight) || HasActivePointerButton(vrLeft);
            return HasActivePointerButton(ResolvePointer());
        }

        private void ReleaseStickyPointerButtons()
        {
            if (HelmVRCompat.TryGetHands(out GoPointer vrLeft, out GoPointer vrRight))
            {
                ReleaseStickyOnPointer(vrRight);
                ReleaseStickyOnPointer(vrLeft);
                return;
            }
            ReleaseStickyOnPointer(ResolvePointer());
        }

        private static void ReleaseStickyOnPointer(GoPointer pointer)
        {
            if (pointer == null) return;
            try
            {
                GoPointerButton sticky = RefStickyButton != null ? RefStickyButton(pointer) : null;
                if (sticky != null) sticky.UnStickyClick();
            }
            catch { }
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
                   coop.Dedicated?.DirectTeleportPoseBlocked!=true &&
                   coop.PlayingCoop &&
                   GameState.playing &&
                   !GameState.currentlyLoading &&
                   !GameState.inCursorMenu &&
                   !coop.CoopMenuOpen &&
                   !coop.MenuTypingText &&
                   coop.GameMenu?.WorldMenuOpen != true &&
                   !coop.WorldGameplayPaused;
        }
    }
}
