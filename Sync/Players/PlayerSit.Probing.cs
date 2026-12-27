using System;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    public sealed partial class PlayerSit
    {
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
            // The embarker's currentBoat goes stale whenever the observer brushes the embark trigger
            // of another boat sailing nearby; the player is still embarked on GameState.currentBoat.
            return LocalEmbark.TryGetFrame(ctrl, out renderFrame, out physicsFrame);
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
                    Vector3? seatRefWorld = null;
                    if (FieldCurrentSmallCol != null)
                    {
                        Vector3 seatRenderWorld = targetRenderFrame.TransformPoint(targetPhysicsFrame.InverseTransformPoint(seatPointInTarget));
                        Vector3 returnRenderWorld = targetRenderFrame.TransformPoint(targetPhysicsFrame.InverseTransformPoint(standReturnInTarget));
                        seatRefWorld = seatRenderWorld;
                        FieldCurrentSmallCol.SetValue(emb, FindContainingSmallEmbarkCollider(targetRenderFrame, seatRenderWorld, returnRenderWorld));
                    }
                    Physics.SyncTransforms();
                    switched = ctrl.parent == targetPhysicsFrame && GameState.currentBoat == targetRenderFrame;
                    if (switched) PlayerEmbarkGuard.SyncAfterScriptedEmbark(emb, targetRenderFrame, targetPhysicsFrame, seatRefWorld);
                }
                else
                {
                    MethodPlayerDisembark.Invoke(emb, null);
                    LevelToTargetFrameYaw(emb.playerObserver, ctrl, onBoat: false);
                    FieldCurrentSmallCol?.SetValue(emb, null);
                    Physics.SyncTransforms();
                    switched = ctrl.parent != null && GameState.currentBoat == null;
                    if (switched) PlayerEmbarkGuard.SyncAfterScriptedDisembark(emb);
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
}
