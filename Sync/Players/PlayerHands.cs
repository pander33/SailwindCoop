using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Samples the LOCAL player's live hand grip targets: held items (crates, brooms, oars, tools)
    /// and ship controls (rotating steering wheel spokes with hand-over-hand regripping, revolving
    /// rope winch cranks, rotary bilge pumps, and temporary dice-cup reaches) using local collider
    /// geometry so ship rotation and wave motion never perturb idle grip coordinates.
    /// </summary>
    internal sealed class LocalHandProbe
    {
        public bool HasRight, HasLeft;
        public bool IsMooringHaul;
        public Vector3 RightWorld, LeftWorld;
        public PickupableItem RightHeldItem { get; private set; }
        public PickupableItem LeftHeldItem { get; private set; }
        public static bool ActiveMooringHaul { get; private set; }

        private Transform _reachAnchor;
        private Vector3 _reachLocal;
        private float _reachUntil;

        /// <summary>Free right hand reaches for a point on an object (e.g. dice cup) for a short duration.</summary>
        public void Reach(Transform anchor, Vector3 local, float seconds)
        {
            _reachAnchor = anchor;
            _reachLocal = local;
            _reachUntil = Time.unscaledTime + seconds;
        }

        private GoPointer _gp;
        private float _gpRetryAt;
        private GoPointerButton _lastGripButton;
        private Collider _lastGripCollider;

        private GPButtonSteeringWheel _trackedWheel;
        private float _lastWheelSpokeDeg;
        private float _unwrappedWheelDeg;

        private static readonly HarmonyLib.AccessTools.FieldRef<GoPointer, GoPointerButton> RefSticky =
            CreateGoPointerButtonRef("stickyClickedButton");
        private static readonly HarmonyLib.AccessTools.FieldRef<GoPointer, GoPointerButton> RefClicked =
            CreateGoPointerButtonRef("clickedButton");

        private static HarmonyLib.AccessTools.FieldRef<GoPointer, GoPointerButton> CreateGoPointerButtonRef(string fieldName)
        {
            try { return HarmonyLib.AccessTools.FieldRefAccess<GoPointer, GoPointerButton>(fieldName); }
            catch { return null; }
        }

        private const float DefaultWheelRadius = 0.23f;
        private const float WheelWrapPeriodDeg = 3960f; // LCM(360°, 110° sector) -> 0.000° wrap seam
        private const float WinchOrbitRadius = 0.13f;
        private const float PumpOrbitRadius = 0.16f;
        private const float CrankHalfGrip = 0.05f;
        private const float BigItemHalfGrip = 0.22f;
        private readonly CargoGrip _cargoGrip = new CargoGrip();

        public void Clear()
        {
            _gp = null;
            _gpRetryAt = 0f;
            _lastGripButton = null;
            _lastGripCollider = null;
            _trackedWheel = null;
            _lastWheelSpokeDeg = 0f;
            _unwrappedWheelDeg = 0f;
            HasRight = HasLeft = false;
            IsMooringHaul = false;
            RightHeldItem = LeftHeldItem = null;
            ActiveMooringHaul = false;
            _reachAnchor = null;
            _cargoGrip.Clear();
        }

        /// <param name="bodyPos">Local player world position (render frame).</param>
        /// <param name="bodyRot">Visual body world rotation (<c>sitWorldRot</c> when seated, else player rotation).</param>
        public void Sample(Vector3 bodyPos, Quaternion bodyRot)
        {
            HasRight = HasLeft = false;
            IsMooringHaul = false;
            RightHeldItem = LeftHeldItem = null;
            try { SampleHands(bodyPos, bodyRot); }
            catch (System.Exception e)
            {
                HasRight = HasLeft = false;
                IsMooringHaul = false;
                RightHeldItem = LeftHeldItem = null;
                Plugin.Logger.LogWarning("[PlayerHands] failed to sample player hands: " + e.Message);
            }
            ActiveMooringHaul = IsMooringHaul;
        }

        private void SampleHands(Vector3 bodyPos, Quaternion bodyRot)
        {
            PickupableItem rightItem = null;
            PickupableItem leftItem = null;
            GoPointerButton button = null;

            if (HelmVRCompat.TryGetHands(out GoPointer vrLeft, out GoPointer vrRight))
            {
                rightItem = vrRight != null ? vrRight.GetHeldItem() : null;
                leftItem = vrLeft != null ? vrLeft.GetHeldItem() : null;
                button = HeldButton(vrRight) ?? HeldButton(vrLeft) ?? HelmVRCompat.FirstGrabbedControl();
            }
            else
            {
                if (_gp == null)
                {
                    if (Time.unscaledTime < _gpRetryAt) return;
                    _gpRetryAt = Time.unscaledTime + 1f;
                    _gp = Object.FindObjectOfType<GoPointer>();
                }
                if (_gp == null) return;
                rightItem = _gp.GetHeldItem();
                button = HeldButton(_gp);
            }

            RightHeldItem = rightItem;
            LeftHeldItem = leftItem;
            PickupableItem item = rightItem ?? leftItem;
            bool heldByLeftOnly = rightItem == null && leftItem != null;
            if (button != null && ((rightItem != null && button == rightItem) || (leftItem != null && button == leftItem)))
                button = null;

            IsMooringHaul = rightItem is PickupableBoatMooringRope || rightItem is MooringRopeLengthAdjuster ||
                            leftItem is PickupableBoatMooringRope || leftItem is MooringRopeLengthAdjuster ||
                            button is GPButtonDockMooring;

            if (!(button is GPButtonSteeringWheel))
                _trackedWheel = null;

            Vector3 side = bodyRot * Vector3.right;
            Vector3 up = bodyRot * Vector3.up;
            Vector3 fwd = bodyRot * Vector3.forward;
            if (rightItem != null && leftItem != null && !ReferenceEquals(rightItem, leftItem))
            {
                RightWorld = rightItem.transform.position - fwd * 0.025f - up * 0.015f;
                LeftWorld = leftItem.transform.position - fwd * 0.025f - up * 0.015f;
                HasRight = HasLeft = true;
            }
            else if (item is ShipItemOar oar && ItemToolGrips.TryOar(oar, out Vector3 oarRight, out Vector3 oarLeft))
            {
                RightWorld = oarRight;
                LeftWorld = oarLeft;
                HasRight = HasLeft = true;
            }
            else if (item is ShipItemFishingRod rod && ItemToolGrips.TryRodHandle(rod, out Vector3 rodHandle))
            {
                if (heldByLeftOnly) { LeftWorld = rodHandle; HasLeft = true; }
                else { RightWorld = rodHandle; HasRight = true; }
            }
            else if (item != null)
            {
                Vector3 p = item.transform.position;
                if (item.big)
                {
                    if (!_cargoGrip.TryGet(item, bodyPos, side, out RightWorld, out LeftWorld))
                    {
                        Vector3 baseHold = p - up * 0.04f - fwd * 0.03f;
                        RightWorld = baseHold + side * BigItemHalfGrip;
                        LeftWorld = baseHold - side * BigItemHalfGrip;
                    }
                    HasRight = HasLeft = true;
                }
                else if (item is ShipItemBroom)
                {
                    // Broom handle runs along item.transform.up (+Y); grip upper & middle shaft with both hands
                    Vector3 shaft = item.transform.up;
                    RightWorld = p + shaft * 0.16f;
                    LeftWorld = p - shaft * 0.14f;
                    HasRight = HasLeft = true;
                }
                else if (heldByLeftOnly)
                {
                    LeftWorld = p - fwd * 0.025f - up * 0.015f;
                    HasLeft = true;
                }
                else
                {
                    RightWorld = p - fwd * 0.025f - up * 0.015f;
                    HasRight = true;
                }
            }

            if (button == null && item == null && _reachAnchor != null && Time.unscaledTime < _reachUntil)
            {
                RightWorld = _reachAnchor.TransformPoint(_reachLocal);
                HasRight = true;
            }
            if (button == null) return;

            if (button is GPButtonSteeringWheel wheel)
            {
                RotaryGripGeometry.SampleSteeringWheelGrips(
                    bodyPos, side, up, fwd,
                    wheel, ResolveGripCollider(wheel),
                    ref _trackedWheel, ref _lastWheelSpokeDeg, ref _unwrappedWheelDeg,
                    out _, out _, out Vector3 wheelR, out Vector3 wheelL);
                if (item != null)
                {
                    if (!HasLeft) { LeftWorld = wheelL; HasLeft = true; }
                    else if (!HasRight) { RightWorld = wheelR; HasRight = true; }
                    return;
                }
                RightWorld = wheelR;
                LeftWorld = wheelL;
                HasRight = HasLeft = true;
                return;
            }

            if (button is GPButtonRopeWinch winch)
            {
                RotaryGripGeometry.SampleRotaryCrankGrips(side, winch, ResolveGripCollider(winch),
                    winch.rotHandle != null ? winch.rotHandle.transform : null,
                    WinchOrbitRadius, out Vector3 crankR, out Vector3 crankL);
                if (item != null)
                {
                    if (!HasLeft) { LeftWorld = crankL; HasLeft = true; }
                    else if (!HasRight) { RightWorld = crankR; HasRight = true; }
                    return;
                }
                RightWorld = crankR;
                LeftWorld = crankL;
                HasRight = HasLeft = true;
                return;
            }

            if (button is BilgePump pump)
            {
                RotaryGripGeometry.SampleRotaryCrankGrips(side, pump, ResolveGripCollider(pump),
                    null, PumpOrbitRadius, out Vector3 pumpR, out Vector3 pumpL);
                if (item != null)
                {
                    if (!HasLeft) { LeftWorld = pumpL; HasLeft = true; }
                    else if (!HasRight) { RightWorld = pumpR; HasRight = true; }
                    return;
                }
                RightWorld = pumpR;
                LeftWorld = pumpL;
                HasRight = HasLeft = true;
                return;
            }

            Vector3 grip = RotaryGripGeometry.ColliderCenterWorld(button, ResolveGripCollider(button));
            if (item != null)
            {
                if (!HasLeft) { LeftWorld = grip; HasLeft = true; }
                else if (!HasRight) { RightWorld = grip; HasRight = true; }
                return;
            }

            RightWorld = grip;
            HasRight = true;
        }

        private static GoPointerButton HeldButton(GoPointer pointer)
        {
            if (pointer == null) return null;
            var sticky = RefSticky != null ? RefSticky(pointer) : null;
            if (sticky != null) return sticky;
            var clicked = RefClicked != null ? RefClicked(pointer) : null;
            return clicked != null && clicked.IsCliked() ? clicked : null;
        }

        private Collider ResolveGripCollider(GoPointerButton button)
        {
            if (!ReferenceEquals(button, _lastGripButton))
            {
                _lastGripButton = button;
                _lastGripCollider = button != null ? button.GetComponent<Collider>() : null;
            }
            return _lastGripCollider;
        }
    }

    internal static class RotaryGripGeometry
    {
        public const float DefaultWheelRadius = 0.23f;
        public const float WheelWrapPeriodDeg = 3960f;
        public const float WinchOrbitRadius = 0.13f;
        public const float PumpOrbitRadius = 0.16f;
        public const float CrankHalfGrip = 0.05f;

        public static void SampleSteeringWheelGrips(
            Vector3 bodyPos,
            Vector3 bodyRight,
            Vector3 bodyUp,
            Vector3 bodyFwd,
            GPButtonSteeringWheel wheel,
            Collider col,
            ref GPButtonSteeringWheel trackedWheel,
            ref float lastSpokeDeg,
            ref float unwrappedDeg,
            out Vector3 center,
            out float radius,
            out Vector3 rightWorld,
            out Vector3 leftWorld)
        {
            Transform wt = wheel.transform;

            // GPButtonSteeringWheel rotates around local +X (wt.right is the wheel axle).
            Vector3 axle = wt.right;
            if (axle.sqrMagnitude < 1e-4f) axle = -bodyFwd;
            else axle.Normalize();
            if (Vector3.Dot(axle, bodyPos - wt.position) < 0f)
                axle = -axle;

            Vector3 rimUp = Vector3.ProjectOnPlane(bodyUp, axle);
            if (rimUp.sqrMagnitude < 1e-4f) rimUp = Vector3.up;
            else rimUp.Normalize();

            Vector3 rimRight = Vector3.ProjectOnPlane(bodyRight, axle);
            if (rimRight.sqrMagnitude < 1e-4f) rimRight = Vector3.Cross(axle, rimUp).normalized;
            else rimRight.Normalize();

            MeasureWheelGeometry(wt, col, axle, out center, out radius);

            Vector3 spoke = Vector3.ProjectOnPlane(wt.up, axle);
            float spokeDeg = spoke.sqrMagnitude > 1e-5f
                ? Mathf.Atan2(Vector3.Dot(spoke, rimRight), Vector3.Dot(spoke, rimUp)) * Mathf.Rad2Deg
                : 0f;

            if (!ReferenceEquals(trackedWheel, wheel))
            {
                trackedWheel = wheel;
                lastSpokeDeg = spokeDeg;
                unwrappedDeg = spokeDeg;
            }
            else
            {
                unwrappedDeg += Mathf.DeltaAngle(lastSpokeDeg, spokeDeg);
                lastSpokeDeg = spokeDeg;
                if (Mathf.Abs(unwrappedDeg) > WheelWrapPeriodDeg * 3f)
                    unwrappedDeg -= Mathf.Round(unwrappedDeg / WheelWrapPeriodDeg) * WheelWrapPeriodDeg;
            }

            AvatarPoseMath.ComputeWheelRimGrips(
                unwrappedDeg,
                out float rAngleDeg,
                out float lAngleDeg,
                out float rLiftM,
                out float lLiftM);

            float rRad = rAngleDeg * Mathf.Deg2Rad;
            float lRad = lAngleDeg * Mathf.Deg2Rad;
            rightWorld = center + (rimRight * Mathf.Sin(rRad) + rimUp * Mathf.Cos(rRad)) * radius + axle * rLiftM;
            leftWorld = center + (rimRight * Mathf.Sin(lRad) + rimUp * Mathf.Cos(lRad)) * radius + axle * lLiftM;
        }

        public static void MeasureWheelGeometry(
            Transform wt,
            Collider col,
            Vector3 axle,
            out Vector3 center,
            out float radius)
        {
            center = wt.position;
            radius = DefaultWheelRadius;
            if (col == null) return;

            Transform ct = col.transform;
            Vector3 scale = ct.lossyScale;
            float sy = Mathf.Abs(scale.y);
            float sz = Mathf.Abs(scale.z);
            Vector3 colCenterWorld = center;
            float localPlanarExt = 0f;

            if (col is BoxCollider box)
            {
                colCenterWorld = ct.TransformPoint(box.center);
                localPlanarExt = Mathf.Max(Mathf.Abs(box.size.y) * 0.5f * sy, Mathf.Abs(box.size.z) * 0.5f * sz);
            }
            else if (col is SphereCollider sph)
            {
                colCenterWorld = ct.TransformPoint(sph.center);
                localPlanarExt = Mathf.Abs(sph.radius) * Mathf.Max(sy, sz);
            }
            else if (col is CapsuleCollider cap)
            {
                colCenterWorld = ct.TransformPoint(cap.center);
                localPlanarExt = Mathf.Max(Mathf.Abs(cap.radius), Mathf.Abs(cap.height) * 0.5f) * Mathf.Max(sy, sz);
            }
            else if (col is MeshCollider mesh && mesh.sharedMesh != null)
            {
                Bounds lb = mesh.sharedMesh.bounds;
                colCenterWorld = ct.TransformPoint(lb.center);
                localPlanarExt = Mathf.Max(lb.extents.y * sy, lb.extents.z * sz);
            }

            if (localPlanarExt > 0.08f)
                radius = Mathf.Clamp(localPlanarExt * 0.80f, 0.16f, 0.36f);

            center += axle * Vector3.Dot(colCenterWorld - center, axle);
        }

        public static void SampleRotaryCrankGrips(
            Vector3 bodyRight,
            GoPointerButton button,
            Collider col,
            Transform handleTransform,
            float fallbackOrbitRadius,
            out Vector3 rightWorld,
            out Vector3 leftWorld)
        {
            Transform bt = button.transform;
            // GPButtonRopeWinch and BilgePump both rotate around local +Z (bt.forward).
            Vector3 axle = bt.forward;
            if (axle.sqrMagnitude < 1e-4f) axle = bodyRight;
            else axle.Normalize();

            Vector3 handleCenter;
            if (handleTransform != null &&
                Vector3.ProjectOnPlane(handleTransform.position - bt.position, axle).sqrMagnitude >= 0.0025f)
            {
                handleCenter = handleTransform.position;
            }
            else
            {
                Vector3 colCenter = ColliderCenterWorld(button, col);
                if (Vector3.ProjectOnPlane(colCenter - bt.position, axle).sqrMagnitude >= 0.0036f)
                    handleCenter = colCenter;
                else
                    handleCenter = bt.position + bt.up * fallbackOrbitRadius;
            }

            Vector3 gripSpan = Vector3.Dot(axle, bodyRight) >= 0f ? axle : -axle;
            rightWorld = handleCenter + gripSpan * CrankHalfGrip;
            leftWorld = handleCenter - gripSpan * CrankHalfGrip;
        }

        public static Vector3 ColliderCenterWorld(GoPointerButton button, Collider col)
        {
            if (col != null)
            {
                Transform ct = col.transform;
                if (col is BoxCollider box) return ct.TransformPoint(box.center);
                if (col is SphereCollider sph) return ct.TransformPoint(sph.center);
                if (col is CapsuleCollider cap) return ct.TransformPoint(cap.center);
                if (col is MeshCollider mesh && mesh.sharedMesh != null) return ct.TransformPoint(mesh.sharedMesh.bounds.center);
                if (col.enabled) return col.bounds.center;
            }
            return button.transform.position;
        }
    }

    internal struct RemoteRotaryAnchor
    {
        public uint NetId;
        public Transform AvatarRoot;
        public GPButtonSteeringWheel Wheel;
        public GPButtonRopeWinch Winch;
        public BilgePump Pump;
        public Collider ControlCollider;
        public bool AnchorRight;
        public bool AnchorLeft;

        public bool IsValid =>
            AvatarRoot != null &&
            (AnchorRight || AnchorLeft) &&
            ((Wheel != null && Wheel.gameObject.activeInHierarchy) ||
             (Winch != null && Winch.gameObject.activeInHierarchy) ||
             (Pump != null && Pump.gameObject.activeInHierarchy));
    }

    /// <summary>
    /// Observer-side re-anchoring of remote avatar hand IK targets onto local boat rotary handles
    /// (steering wheels, rope winches, bilge pumps) so avatar hands track the rendered handle on this
    /// machine with zero phase lag and zero clock skew.
    /// </summary>
    internal static class ObserverRotaryHands
    {
        private const float MaxGrabRadiusSq = 2.15f * 2.15f;
        private const float CacheRefreshSec = 2.0f;

        private sealed class BoatRotaryCache
        {
            public Transform Boat;
            public float RefreshedAt;
            public GPButtonSteeringWheel[] Wheels;
            public Collider[] WheelCols;
            public GPButtonRopeWinch[] Winches;
            public Collider[] WinchCols;
            public BilgePump[] Pumps;
            public Collider[] PumpCols;
        }

        private sealed class WheelTrack
        {
            public GPButtonSteeringWheel Wheel;
            public float LastSpokeDeg;
            public float UnwrappedDeg;
        }

        private static readonly System.Collections.Generic.Dictionary<Transform, BoatRotaryCache> _boats =
            new System.Collections.Generic.Dictionary<Transform, BoatRotaryCache>();
        private static readonly System.Collections.Generic.Dictionary<uint, WheelTrack> _wheels =
            new System.Collections.Generic.Dictionary<uint, WheelTrack>();
        private static readonly System.Collections.Generic.List<Transform> _pruneScratch =
            new System.Collections.Generic.List<Transform>();

        public static void ClearAvatar(uint netId) => _wheels.Remove(netId);

        public static void ClearAll()
        {
            _boats.Clear();
            _wheels.Clear();
        }

        public static bool TryResolve(
            uint netId,
            Transform boat,
            Transform avatarRoot,
            Vector3 decodedLocalR,
            Vector3 decodedLocalL,
            out Vector3 alignedLocalR,
            out Vector3 alignedLocalL,
            out RemoteRotaryAnchor anchor)
        {
            alignedLocalR = decodedLocalR;
            alignedLocalL = decodedLocalL;
            anchor = default;
            if (boat == null || avatarRoot == null) return false;

            BoatRotaryCache cache = GetOrRefreshCache(boat);
            Vector3 avatarPos = avatarRoot.position;
            Vector3 chestPos = avatarPos + avatarRoot.up * 1.0f;
            Vector3 bodyRight = avatarRoot.right;
            Vector3 bodyUp = avatarRoot.up;
            Vector3 bodyFwd = avatarRoot.forward;

            Vector3 decR = avatarRoot.TransformPoint(decodedLocalR);
            Vector3 decL = avatarRoot.TransformPoint(decodedLocalL);
            Vector3 decMid = (decR + decL) * 0.5f;
            float decSpanSq = (decR - decL).sqrMagnitude;

            if (decSpanSq >= 0.14f * 0.14f && cache.Wheels.Length > 0)
            {
                int bestWheelIdx = -1;
                float bestScore = float.MaxValue;
                GPButtonSteeringWheel bestWheel = null;
                Collider bestCol = null;

                for (int i = 0; i < cache.Wheels.Length; i++)
                {
                    GPButtonSteeringWheel wheel = cache.Wheels[i];
                    if (wheel == null || !wheel.gameObject.activeInHierarchy) continue;
                    Transform wt = wheel.transform;
                    if (!WithinGrabRadius(wt.position, avatarPos, chestPos)) continue;

                    Vector3 axle = wt.right;
                    if (axle.sqrMagnitude < 1e-4f) axle = -bodyFwd;
                    else axle.Normalize();
                    if (Vector3.Dot(axle, chestPos - wt.position) < 0f) axle = -axle;

                    RotaryGripGeometry.MeasureWheelGeometry(wt, cache.WheelCols[i], axle, out Vector3 center, out float radius);
                    float maxDist = radius + 0.42f;
                    float maxDistSq = maxDist * maxDist;
                    float midDistSq = (decMid - center).sqrMagnitude;
                    if (midDistSq > maxDistSq) continue;
                    if ((decR - center).sqrMagnitude > maxDistSq || (decL - center).sqrMagnitude > maxDistSq) continue;

                    float score = midDistSq;
                    if (ControlsSync.Instance != null && ControlsSync.Instance.TryGetActiveRemoteWheelInput(wheel, out float wheelIn) && Mathf.Abs(wheelIn) > 0.01f)
                        score *= 0.5f;

                    if (score < bestScore)
                    {
                        bestScore = score;
                        bestWheelIdx = i;
                        bestWheel = wheel;
                        bestCol = cache.WheelCols[i];
                    }
                }

                if (bestWheelIdx >= 0)
                {
                    WheelTrack track = GetOrCreateWheelTrack(netId);
                    RotaryGripGeometry.SampleSteeringWheelGrips(
                        chestPos, bodyRight, bodyUp, bodyFwd,
                        bestWheel, bestCol,
                        ref track.Wheel, ref track.LastSpokeDeg, ref track.UnwrappedDeg,
                        out _, out _, out Vector3 bestR, out Vector3 bestL);

                    alignedLocalR = avatarRoot.InverseTransformPoint(bestR);
                    alignedLocalL = avatarRoot.InverseTransformPoint(bestL);
                    anchor = new RemoteRotaryAnchor
                    {
                        NetId = netId,
                        AvatarRoot = avatarRoot,
                        Wheel = bestWheel,
                        ControlCollider = bestCol,
                        AnchorRight = true,
                        AnchorLeft = true,
                    };
                    return true;
                }
            }

            if (decSpanSq <= 0.28f * 0.28f)
            {
                const float maxPivotMatchSq = 0.42f * 0.42f;
                float bestScore = maxPivotMatchSq;
                GPButtonRopeWinch bestWinch = null;
                BilgePump bestPump = null;
                Collider bestCol = null;

                for (int i = 0; i < cache.Winches.Length; i++)
                {
                    GPButtonRopeWinch winch = cache.Winches[i];
                    if (winch == null || !winch.gameObject.activeInHierarchy) continue;
                    if (!WithinGrabRadius(winch.transform.position, avatarPos, chestPos)) continue;
                    float dSq = (decMid - winch.transform.position).sqrMagnitude;
                    if (dSq >= bestScore) continue;
                    bestScore = dSq;
                    bestWinch = winch;
                    bestPump = null;
                    bestCol = cache.WinchCols[i];
                }

                for (int i = 0; i < cache.Pumps.Length; i++)
                {
                    BilgePump pump = cache.Pumps[i];
                    if (pump == null || !pump.gameObject.activeInHierarchy) continue;
                    if (!WithinGrabRadius(pump.transform.position, avatarPos, chestPos)) continue;
                    float dSq = (decMid - pump.transform.position).sqrMagnitude;
                    if (dSq >= bestScore) continue;
                    bestScore = dSq;
                    bestWinch = null;
                    bestPump = pump;
                    bestCol = cache.PumpCols[i];
                }

                if (bestWinch != null)
                {
                    _wheels.Remove(netId);
                    RotaryGripGeometry.SampleRotaryCrankGrips(
                        bodyRight, bestWinch, bestCol,
                        bestWinch.rotHandle != null ? bestWinch.rotHandle.transform : null,
                        RotaryGripGeometry.WinchOrbitRadius, out Vector3 bestR, out Vector3 bestL);
                    alignedLocalR = avatarRoot.InverseTransformPoint(bestR);
                    alignedLocalL = avatarRoot.InverseTransformPoint(bestL);
                    anchor = new RemoteRotaryAnchor
                    {
                        NetId = netId,
                        AvatarRoot = avatarRoot,
                        Winch = bestWinch,
                        ControlCollider = bestCol,
                        AnchorRight = true,
                        AnchorLeft = true,
                    };
                    return true;
                }

                if (bestPump != null)
                {
                    _wheels.Remove(netId);
                    RotaryGripGeometry.SampleRotaryCrankGrips(
                        bodyRight, bestPump, bestCol,
                        null, RotaryGripGeometry.PumpOrbitRadius, out Vector3 bestR, out Vector3 bestL);
                    alignedLocalR = avatarRoot.InverseTransformPoint(bestR);
                    alignedLocalL = avatarRoot.InverseTransformPoint(bestL);
                    anchor = new RemoteRotaryAnchor
                    {
                        NetId = netId,
                        AvatarRoot = avatarRoot,
                        Pump = bestPump,
                        ControlCollider = bestCol,
                        AnchorRight = true,
                        AnchorLeft = true,
                    };
                    return true;
                }
            }

            return false;
        }

        public static bool TryReanchorLate(in RemoteRotaryAnchor anchor, out Vector3 alignedLocalR, out Vector3 alignedLocalL)
        {
            alignedLocalR = Vector3.zero;
            alignedLocalL = Vector3.zero;
            if (!anchor.IsValid) return false;

            Transform root = anchor.AvatarRoot;
            Vector3 bodyRight = root.right;
            Vector3 rightW, leftW;
            if (anchor.Wheel != null)
            {
                WheelTrack track = GetOrCreateWheelTrack(anchor.NetId);
                RotaryGripGeometry.SampleSteeringWheelGrips(
                    root.position + root.up * 1.0f, bodyRight, root.up, root.forward,
                    anchor.Wheel, anchor.ControlCollider,
                    ref track.Wheel, ref track.LastSpokeDeg, ref track.UnwrappedDeg,
                    out _, out _, out rightW, out leftW);
            }
            else if (anchor.Winch != null)
            {
                RotaryGripGeometry.SampleRotaryCrankGrips(
                    bodyRight, anchor.Winch, anchor.ControlCollider,
                    anchor.Winch.rotHandle != null ? anchor.Winch.rotHandle.transform : null,
                    RotaryGripGeometry.WinchOrbitRadius, out rightW, out leftW);
            }
            else if (anchor.Pump != null)
            {
                RotaryGripGeometry.SampleRotaryCrankGrips(
                    bodyRight, anchor.Pump, anchor.ControlCollider,
                    null, RotaryGripGeometry.PumpOrbitRadius, out rightW, out leftW);
            }
            else
            {
                return false;
            }

            alignedLocalR = root.InverseTransformPoint(rightW);
            alignedLocalL = root.InverseTransformPoint(leftW);
            return true;
        }

        private static bool WithinGrabRadius(Vector3 targetPos, Vector3 avatarPos, Vector3 chestPos)
            => (targetPos - avatarPos).sqrMagnitude <= MaxGrabRadiusSq ||
               (targetPos - chestPos).sqrMagnitude <= MaxGrabRadiusSq;

        private static WheelTrack GetOrCreateWheelTrack(uint netId)
        {
            if (!_wheels.TryGetValue(netId, out WheelTrack track))
            {
                track = new WheelTrack();
                _wheels[netId] = track;
            }
            return track;
        }

        private static BoatRotaryCache GetOrRefreshCache(Transform boat)
        {
            float now = Time.unscaledTime;
            if (_boats.TryGetValue(boat, out BoatRotaryCache cache) &&
                cache.Boat != null &&
                now - cache.RefreshedAt < CacheRefreshSec)
                return cache;

            if (_boats.Count > 8)
            {
                _pruneScratch.Clear();
                foreach (var kv in _boats)
                    if (kv.Key == null) _pruneScratch.Add(kv.Key);
                for (int i = 0; i < _pruneScratch.Count; i++)
                    _boats.Remove(_pruneScratch[i]);
                _pruneScratch.Clear();
            }

            var wheels = boat.GetComponentsInChildren<GPButtonSteeringWheel>(true);
            var winches = boat.GetComponentsInChildren<GPButtonRopeWinch>(true);
            var pumps = boat.GetComponentsInChildren<BilgePump>(true);

            cache = new BoatRotaryCache
            {
                Boat = boat,
                RefreshedAt = now,
                Wheels = wheels,
                WheelCols = ResolveColliders(wheels),
                Winches = winches,
                WinchCols = ResolveColliders(winches),
                Pumps = pumps,
                PumpCols = ResolveColliders(pumps),
            };
            _boats[boat] = cache;
            return cache;
        }

        private static Collider[] ResolveColliders<T>(T[] buttons) where T : GoPointerButton
        {
            var cols = new Collider[buttons.Length];
            for (int i = 0; i < buttons.Length; i++)
                cols[i] = buttons[i] != null ? buttons[i].GetComponent<Collider>() : null;
            return cols;
        }
    }

    internal static class ObserverMooringHands
    {
        private const float CacheRefreshSec = 2.0f;
        private const float MatchRadiusSq = 0.45f * 0.45f;

        private static PickupableBoatMooringRope[] _ropes;
        private static MooringRopeLengthAdjuster[] _adjusters;
        private static float _refreshedAt = -999f;

        public static void ClearAll()
        {
            _ropes = null;
            _adjusters = null;
            _refreshedAt = -999f;
        }

        public static bool IsRemoteHauling(uint netId, AvatarArmIk ik)
        {
            if (netId == 0u || ik == null || !CrewMusic.Active) return false;
            if (ItemSync.Instance?.HeldItemOf(netId) != null) return false;

            bool hasR = ik.TryGetTargetWorld(true, out Vector3 rWorld);
            bool hasL = ik.TryGetTargetWorld(false, out Vector3 lWorld);
            if (!hasR && !hasL) return false;

            float now = Time.unscaledTime;
            if (_ropes == null || now - _refreshedAt >= CacheRefreshSec)
            {
                _ropes = Object.FindObjectsOfType<PickupableBoatMooringRope>();
                _adjusters = Object.FindObjectsOfType<MooringRopeLengthAdjuster>();
                _refreshedAt = now;
            }

            if (_ropes != null)
            {
                for (int i = 0; i < _ropes.Length; i++)
                {
                    var r = _ropes[i];
                    if (r == null || r.held != null || r.gameObject.layer != 2) continue;
                    Vector3 pos = r.transform.position;
                    if ((hasR && (pos - rWorld).sqrMagnitude <= MatchRadiusSq) ||
                        (hasL && (pos - lWorld).sqrMagnitude <= MatchRadiusSq))
                        return true;
                }
            }

            if (_adjusters != null)
            {
                for (int i = 0; i < _adjusters.Length; i++)
                {
                    var adj = _adjusters[i];
                    if (adj == null || adj.held != null || adj.gameObject.layer != 2) continue;
                    Vector3 pos = adj.transform.position;
                    if ((hasR && (pos - rWorld).sqrMagnitude <= MatchRadiusSq) ||
                        (hasL && (pos - lWorld).sqrMagnitude <= MatchRadiusSq))
                        return true;
                }
            }

            return false;
        }
    }

    /// <summary>
    /// Analytical two-bone arm IK with bilateral pre-solve torso reach assist, clavicle elevation,
    /// zero-holonomy bind-reset solving, adaptive elevation-aware elbow pole vector, and calibrated
    /// wrist (<c>Hand_L/R</c>) orientation.
    /// </summary>
    internal sealed class AvatarArmIk
    {
        private sealed class Arm
        {
            public Transform Clavicle, Upper, Lower, Hand;
            public Quaternion ClavicleBind, UpperBind, LowerBind, HandBind;
            public Quaternion ClavModelToBone, ClavBoneToModel;
            public Quaternion HandModelToBone, HandBoneToModel;
            public Quaternion UpperFrameInv, LowerFrameInv;
            public bool HasPlaneFrames;
            public float Side;            // +1 right, -1 left
            public bool Active;
            public Vector3 Target;        // in avatar root frame, or shoulder-relative fractions of reach
            public bool TargetRelative;
            public bool Smooth;
            public bool HasWrist;
            public AvatarPoseMath.BoneEuler WristEuler;

            public bool HasOverlay;
            public bool OverlayOverridesActive;
            public Vector3 OverlayRelTarget;
            public bool OverlayHasWrist;
            public AvatarPoseMath.BoneEuler OverlayWrist;

            public bool EffectiveHasWrist;
            public AvatarPoseMath.BoneEuler EffectiveWrist;
            public bool AppliedOverlayOverride;
            public bool ReturningFromOverlayOverride;
            public float OverlayReturnSeconds;
            public Vector3 LastSolvedTargetWorld;

            public Vector3 Smoothed;
            public bool SmoothedRelative;
            public bool HasSmoothed;
            public bool Lockstep;
            public float Weight;
            public float TargetWeight = 1f;
            public bool Usable => Upper != null && Lower != null && Hand != null;
        }

        private readonly Transform _root;
        private readonly Transform _model;
        private Transform _spine2;
        private Quaternion _spine2Bind = Quaternion.identity;
        private Quaternion _spine2ModelToBone = Quaternion.identity;
        private Quaternion _spine2BoneToModel = Quaternion.identity;
        private Transform _head;
        private Quaternion _headBind = Quaternion.identity;
        private Quaternion _headModelToBone = Quaternion.identity;
        private Quaternion _headBoneToModel = Quaternion.identity;

        private readonly Arm _right = new Arm { Side = 1f };
        private readonly Arm _left = new Arm { Side = -1f };

        private bool _hasEmoteBodyAccent;
        private AvatarPoseMath.BoneEuler _emoteSpineAdd;
        private AvatarPoseMath.BoneEuler _emoteHeadAdd;
        private float _emoteShrugLift;

        /// <summary>
        /// Restore shoulder/elbow/wrist/spine bind rotations before solving when no locomotion driver resets them.
        /// </summary>
        public bool RestoreBind;

        public Transform RightHand => _right.Hand;
        internal Transform LeftHand => _left.Hand;
        public Transform RightForearm => _right.Lower;
        internal Transform RightUpper => _right.Upper;
        internal Transform LeftUpper => _left.Upper;
        internal Transform LeftForearm => _left.Lower;
        public bool RightUsable => _right.Usable;
        public bool LeftUsable => _left.Usable;
        public float RightWeight => _right.Weight;
        public float LeftWeight => _left.Weight;
        public bool RightActive => _right.Active;
        public bool LeftActive => _left.Active;
        internal bool LeftGesture => _left.Active && _left.TargetRelative;

        // Synty hand bones start at the wrist. The mirrored bind axes point
        // down the fingers (+X on the right, -X on the left).
        internal Vector3 Palm(bool right)
        {
            Transform hand = (right ? _right : _left).Hand;
            Vector3 offset = new Vector3(0.083f, 0.015f, -0.016f);
            return hand.position + hand.rotation * (right ? offset : -offset);
        }

        internal bool TryMouth(out Vector3 mouth, out Quaternion face)
        {
            mouth = default;
            face = Quaternion.identity;
            if (_head == null) return false;
            face = _head.rotation * _headModelToBone;
            mouth = _head.position + face * new Vector3(0f, 0.015f, 0.135f);
            return true;
        }

        public bool TryGetTargetWorld(bool right, out Vector3 world)
        {
            Arm arm = right ? _right : _left;
            if (arm.Active && !arm.TargetRelative && _root != null)
            {
                world = _root.TransformPoint(arm.Target);
                return true;
            }
            world = Vector3.zero;
            return false;
        }

        /// <summary>
        /// World-space displacement applied to the right hand by an item-carrying action overlay
        /// (e.g. bringing pipe/elixir to mouth), so remote 1-handed held props travel with the hand.
        /// </summary>
        public bool TryGetRightOverlayWorldShift(out Vector3 worldShift, out float returnWeight)
        {
            worldShift = Vector3.zero;
            returnWeight = 0f;
            if (!_right.Active || _right.TargetRelative ||
                (!_right.AppliedOverlayOverride && !_right.ReturningFromOverlayOverride) ||
                _right.Weight <= 0.001f || _root == null)
                return false;
            float smoothW = Mathf.SmoothStep(0f, 1f, _right.Weight);
            // The analytic wrist is clamped to arm reach but a native carry target can
            // lie beyond it. Their distance is not a valid end condition by itself.
            returnWeight = _right.ReturningFromOverlayOverride
                ? smoothW * AvatarPoseMath.HeldOverlayReturnWeight(_right.OverlayReturnSeconds)
                : smoothW;
            if (returnWeight <= 1e-4f)
            {
                _right.ReturningFromOverlayOverride = false;
                return false;
            }
            Vector3 baseWorld = _root.TransformPoint(_right.Target);
            worldShift = (_right.LastSolvedTargetWorld - baseWorld) * returnWeight;
            if (worldShift.sqrMagnitude <= 1e-6f && _right.ReturningFromOverlayOverride)
            {
                _right.ReturningFromOverlayOverride = false;
                return false;
            }
            return true;
        }

        public bool TryGetRightOverlayWorldShift(out Vector3 worldShift)
            => TryGetRightOverlayWorldShift(out worldShift, out _);

        public void CancelHeldItemShift()
        {
            _right.AppliedOverlayOverride = false;
            _right.ReturningFromOverlayOverride = false;
            _right.OverlayOverridesActive = false;
        }

        private AvatarArmIk(Transform root, Transform model)
        {
            _root = root;
            _model = model;
        }

        public static AvatarArmIk TryCreate(Transform root, Transform model)
        {
            try
            {
                AvatarArmIk ik = Create(root, model);
                if (ik == null) return null;
                Quaternion invModel = Quaternion.Inverse(model.rotation);
                Capture(ik._right, invModel);
                Capture(ik._left, invModel);

                ik._spine2 = Find(model, "Spine_02") ?? Find(model, "Spine_01");
                if (ik._spine2 != null)
                {
                    ik._spine2Bind = ik._spine2.localRotation;
                    Quaternion bm = invModel * ik._spine2.rotation;
                    ik._spine2BoneToModel = bm;
                    ik._spine2ModelToBone = Quaternion.Inverse(bm);
                }

                ik._head = Find(model, "Head") ?? Find(model, "Neck");
                if (ik._head != null)
                {
                    ik._headBind = ik._head.localRotation;
                    Quaternion hm = invModel * ik._head.rotation;
                    ik._headBoneToModel = hm;
                    ik._headModelToBone = Quaternion.Inverse(hm);
                }
                return ik;
            }
            catch (System.Exception e)
            {
                Plugin.Logger.LogWarning("[PlayerHands] failed to initialize arm IK: " + e.Message);
                return null;
            }
        }

        private static void Capture(Arm arm, Quaternion invModel)
        {
            if (!arm.Usable) return;
            arm.UpperBind = arm.Upper.localRotation;
            arm.LowerBind = arm.Lower.localRotation;
            arm.HandBind = arm.Hand.localRotation;
            Quaternion handModel = invModel * arm.Hand.rotation;
            arm.HandBoneToModel = handModel;
            arm.HandModelToBone = Quaternion.Inverse(handModel);

            // Capture twist-free bind plane frames so 2-bone IK aligns both segments to the
            // (shoulder -> elbow -> hand) bend plane with a pure 1-DOF elbow hinge and zero
            // axial holonomy flip on overhead reaches.
            arm.HasPlaneFrames = false;
            Vector3 uBindModel = invModel * (arm.Lower.position - arm.Upper.position);
            Vector3 lBindModel = invModel * (arm.Hand.position - arm.Lower.position);
            if (uBindModel.sqrMagnitude > 1e-5f && lBindModel.sqrMagnitude > 1e-5f)
            {
                uBindModel.Normalize();
                lBindModel.Normalize();
                Vector3 uBackModel = Vector3.ProjectOnPlane(-Vector3.forward, uBindModel);
                if (uBackModel.sqrMagnitude < 1e-5f)
                    uBackModel = Vector3.ProjectOnPlane(Vector3.right * arm.Side, uBindModel);
                Vector3 lBackModel = Vector3.ProjectOnPlane(-Vector3.forward, lBindModel);
                if (lBackModel.sqrMagnitude < 1e-5f)
                    lBackModel = Vector3.ProjectOnPlane(Vector3.right * arm.Side, lBindModel);
                if (uBackModel.sqrMagnitude > 1e-5f && lBackModel.sqrMagnitude > 1e-5f)
                {
                    uBackModel.Normalize();
                    lBackModel.Normalize();
                    Quaternion upperModelToBone = Quaternion.Inverse(invModel * arm.Upper.rotation);
                    Quaternion lowerModelToBone = Quaternion.Inverse(invModel * arm.Lower.rotation);
                    arm.UpperFrameInv = Quaternion.Inverse(upperModelToBone * Quaternion.LookRotation(uBindModel, uBackModel));
                    arm.LowerFrameInv = Quaternion.Inverse(lowerModelToBone * Quaternion.LookRotation(lBindModel, lBackModel));
                    arm.HasPlaneFrames = true;
                }
            }

            if (arm.Clavicle != null)
            {
                arm.ClavicleBind = arm.Clavicle.localRotation;
                Quaternion clavModel = invModel * arm.Clavicle.rotation;
                arm.ClavBoneToModel = clavModel;
                arm.ClavModelToBone = Quaternion.Inverse(clavModel);
            }
        }

        private static AvatarArmIk Create(Transform root, Transform model)
        {
            var ik = new AvatarArmIk(root, model);
            FindByName(model, ik._right, "R", "Right");
            FindByName(model, ik._left, "L", "Left");
            return ik._right.Usable || ik._left.Usable ? ik : null;
        }

        private static void FindByName(Transform model, Arm arm, string s, string word)
        {
            string[][] sets =
            {
                new[] { "Clavicle_" + s, "Shoulder_" + s, "Elbow_" + s, "Hand_" + s },
                new[] { "mixamorig:" + word + "Shoulder", "mixamorig:" + word + "Arm", "mixamorig:" + word + "ForeArm", "mixamorig:" + word + "Hand" },
                new[] { word + "Shoulder", word + "Arm", word + "ForeArm", word + "Hand" },
                new[] { "Clavicle_" + s, "UpperArm_" + s, "LowerArm_" + s, "Hand_" + s },
            };
            foreach (var set in sets)
            {
                Transform upper = Find(model, set[1]);
                Transform lower = upper != null ? Find(upper, set[2]) : null;
                if (lower == null) continue;
                Transform hand = Find(lower, set[3]);
                if (hand == null && lower.childCount > 0) hand = lower.GetChild(0);
                if (hand == null) continue;
                arm.Clavicle = Find(model, set[0]);
                if (arm.Clavicle != null && !upper.IsChildOf(arm.Clavicle))
                    arm.Clavicle = null;
                arm.Upper = upper;
                arm.Lower = lower;
                arm.Hand = hand;
                return;
            }
        }

        private static Transform Find(Transform root, string name)
        {
            if (root == null) return null;
            if (root.name == name) return root;
            for (int i = 0; i < root.childCount; i++)
            {
                var r = Find(root.GetChild(i), name);
                if (r != null) return r;
            }
            return null;
        }

        public void SetTarget(
            bool right,
            bool active,
            Vector3 target,
            bool relative = false,
            bool smooth = true,
            bool hasWrist = false,
            AvatarPoseMath.BoneEuler wristEuler = default,
            bool lockstep = false,
            float targetWeight = 1f)
        {
            Arm arm = right ? _right : _left;
            arm.HasOverlay = false;
            arm.OverlayOverridesActive = false;
            arm.Active = active;
            if (!active)
            {
                arm.HasWrist = false;
                arm.Lockstep = false;
                arm.TargetWeight = 0f;
                arm.ReturningFromOverlayOverride = false;
                return;
            }
            arm.TargetRelative = relative;
            arm.Target = target;
            arm.Smooth = smooth;
            arm.HasWrist = hasWrist;
            arm.WristEuler = wristEuler;
            arm.Lockstep = lockstep;
            arm.TargetWeight = Mathf.Clamp01(targetWeight);
        }

        public void UpdateLockstepTarget(bool right, Vector3 target)
        {
            Arm arm = right ? _right : _left;
            if (!arm.Active || arm.TargetRelative || !arm.Lockstep) return;
            if (arm.HasOverlay && arm.OverlayOverridesActive) return;
            arm.Target = target;
        }

        /// <summary>Transient 1-frame procedural action overlay (drinking, eating, pipe, pour, oakum, climbing).</summary>
        public void SetOverlayTarget(
            bool right,
            Vector3 relTarget,
            bool hasWrist = false,
            AvatarPoseMath.BoneEuler wristEuler = default,
            bool overridesActive = false)
        {
            Arm arm = right ? _right : _left;
            arm.HasOverlay = true;
            arm.OverlayOverridesActive = overridesActive;
            arm.OverlayRelTarget = relTarget;
            arm.OverlayHasWrist = hasWrist;
            arm.OverlayWrist = wristEuler;
        }

        public void SetBodyAccent(
            in AvatarPoseMath.BoneEuler spineAdd,
            in AvatarPoseMath.BoneEuler headAdd,
            float shrugLift)
        {
            _hasEmoteBodyAccent = Mathf.Abs(spineAdd.Pitch) > 0.01f || Mathf.Abs(spineAdd.Yaw) > 0.01f || Mathf.Abs(spineAdd.Roll) > 0.01f ||
                                  Mathf.Abs(headAdd.Pitch) > 0.01f || Mathf.Abs(headAdd.Yaw) > 0.01f || Mathf.Abs(headAdd.Roll) > 0.01f ||
                                  shrugLift > 0.005f;
            _emoteSpineAdd = spineAdd;
            _emoteHeadAdd = headAdd;
            _emoteShrugLift = shrugLift;
        }

        public void ClearBodyAccent()
        {
            _hasEmoteBodyAccent = false;
            _emoteShrugLift = 0f;
        }

        private bool TryConvertSmoothedSpace(Arm arm, bool toRelative, out Vector3 converted)
        {
            converted = Vector3.zero;
            if (!arm.Usable || _root == null) return false;
            Vector3 a = arm.Upper.position;
            float reach = Vector3.Distance(a, arm.Lower.position) + Vector3.Distance(arm.Lower.position, arm.Hand.position);
            if (reach < 1e-4f) return false;

            Vector3 world = arm.SmoothedRelative
                ? a + _root.right * (arm.Side * arm.Smoothed.x * reach)
                    + _root.up * (arm.Smoothed.y * reach)
                    + _root.forward * (arm.Smoothed.z * reach)
                : _root.TransformPoint(arm.Smoothed);

            if (toRelative)
            {
                Vector3 d = (world - a) / reach;
                converted = new Vector3(
                    Vector3.Dot(d, _root.right) * arm.Side,
                    Vector3.Dot(d, _root.up),
                    Vector3.Dot(d, _root.forward));
            }
            else
            {
                converted = _root.InverseTransformPoint(world);
            }
            return true;
        }

        public void Solve(float? explicitDt = null)
        {
            bool advanceFilter = !explicitDt.HasValue || explicitDt.Value > 0f;
            float dt = explicitDt.HasValue
                ? Mathf.Max(explicitDt.Value, 0f)
                : Mathf.Max(Time.deltaTime > 0f ? Time.deltaTime : Mathf.Min(Time.unscaledDeltaTime, 0.1f), 1e-4f);

            if (RestoreBind)
            {
                if (_spine2 != null) _spine2.localRotation = _spine2Bind;
                if (_head != null) _head.localRotation = _headBind;
            }

            if (_hasEmoteBodyAccent)
            {
                ApplyAdditiveCalibrated(_spine2, _spine2ModelToBone, _spine2BoneToModel, in _emoteSpineAdd);
                ApplyAdditiveCalibrated(_head, _headModelToBone, _headBoneToModel, in _emoteHeadAdd);
            }

            // Step 1: Advance smoothing & compute combined bilateral _spine2 reach assist BEFORE solving either arm,
            // so left-arm torso lean never shifts an already-solved right hand off target!
            AdvanceArmFilter(_right, dt, advanceFilter, out float spinePitchR, out float spineYawR);
            AdvanceArmFilter(_left, dt, advanceFilter, out float spinePitchL, out float spineYawL);

            if (_spine2 != null)
            {
                float combinedPitch = Mathf.Max(spinePitchR, spinePitchL);
                float combinedYaw = Mathf.Clamp(spineYawR + spineYawL, -7f, 7f);
                if (combinedPitch > 0.01f || Mathf.Abs(combinedYaw) > 0.01f)
                {
                    var reachTorso = new AvatarPoseMath.BoneEuler(combinedPitch, combinedYaw, 0f);
                    ApplyAdditiveCalibrated(_spine2, _spine2ModelToBone, _spine2BoneToModel, in reachTorso);
                }
            }

            // Step 2: Solve each arm's clavicle, shoulder, forearm, and wrist cleanly from bind pose
            SolveArmKinematics(_right);
            SolveArmKinematics(_left);

            _right.HasOverlay = false;
            _right.OverlayOverridesActive = false;
            _left.HasOverlay = false;
            _left.OverlayOverridesActive = false;
        }

        public void SnapToTargets()
        {
            SnapArm(_right);
            SnapArm(_left);
        }

        private static void SnapArm(Arm arm)
        {
            arm.Weight = arm.Active ? arm.TargetWeight : 0f;
            arm.Smoothed = arm.Target;
            arm.SmoothedRelative = arm.TargetRelative;
            arm.HasSmoothed = arm.Active;
            arm.AppliedOverlayOverride = false;
            arm.ReturningFromOverlayOverride = false;
        }

        private void AdvanceArmFilter(Arm arm, float dt, bool advanceFilter, out float torsoPitch, out float torsoYaw)
        {
            torsoPitch = 0f;
            torsoYaw = 0f;
            bool wasOverlayOverride = arm.AppliedOverlayOverride;
            arm.AppliedOverlayOverride = false;
            if (!arm.Usable)
            {
                arm.ReturningFromOverlayOverride = false;
                return;
            }

            bool useOverlayPos = arm.HasOverlay && (!arm.Active || arm.OverlayOverridesActive);
            bool wantActive = arm.Active || arm.HasOverlay;
            bool effRelative = useOverlayPos ? true : arm.TargetRelative;
            Vector3 effTarget = useOverlayPos ? arm.OverlayRelTarget : arm.Target;
            bool effSmooth = useOverlayPos ? true : arm.Smooth;
            arm.EffectiveHasWrist = useOverlayPos ? arm.OverlayHasWrist : arm.HasWrist;
            arm.EffectiveWrist = useOverlayPos ? arm.OverlayWrist : arm.WristEuler;
            if (useOverlayPos && arm.Active)
            {
                arm.AppliedOverlayOverride = true;
                arm.ReturningFromOverlayOverride = false;
            }
            else if (wasOverlayOverride && arm.Active && !arm.TargetRelative)
            {
                arm.ReturningFromOverlayOverride = true;
                arm.OverlayReturnSeconds = 0f;
            }
            else if (!arm.Active || arm.TargetRelative)
            {
                arm.ReturningFromOverlayOverride = false;
            }

            if (arm.ReturningFromOverlayOverride && advanceFilter) arm.OverlayReturnSeconds += dt;

            float goalWeight = arm.HasOverlay ? 1f : (wantActive ? arm.TargetWeight : 0f);
            if (advanceFilter)
                arm.Weight = Mathf.MoveTowards(arm.Weight, goalWeight, dt * 7.5f);

            if (arm.Weight <= 0.001f)
            {
                arm.HasSmoothed = false;
                arm.ReturningFromOverlayOverride = false;
                return;
            }

            if (wantActive)
            {
                if (arm.HasSmoothed && arm.SmoothedRelative != effRelative)
                {
                    if (TryConvertSmoothedSpace(arm, effRelative, out Vector3 conv))
                        arm.Smoothed = conv;
                    else
                        arm.HasSmoothed = false;
                    arm.SmoothedRelative = effRelative;
                }

                if (!arm.HasSmoothed)
                {
                    arm.Smoothed = effTarget;
                    arm.SmoothedRelative = effRelative;
                    arm.HasSmoothed = true;
                }
                else if (arm.Lockstep && !useOverlayPos && !effRelative &&
                         (arm.Smoothed - effTarget).sqrMagnitude <= 0.08f * 0.08f)
                {
                    arm.Smoothed = effTarget;
                }
                else if (advanceFilter)
                {
                    float rate = (arm.Lockstep && !useOverlayPos) ? 24f : (effSmooth ? 16f : 42f);
                    arm.Smoothed = Vector3.Lerp(arm.Smoothed, effTarget, 1f - Mathf.Exp(-rate * dt));
                }
            }

            if (_spine2 != null && !arm.SmoothedRelative && _root != null)
            {
                Vector3 a0 = arm.Upper.position;
                float reach0 = Vector3.Distance(a0, arm.Lower.position) + Vector3.Distance(arm.Lower.position, arm.Hand.position);
                if (reach0 > 1e-4f)
                {
                    Vector3 prelimWorld = _root.TransformPoint(arm.Smoothed);
                    Vector3 prelimVec = prelimWorld - a0;
                    float prelimDist = prelimVec.magnitude;
                    if (prelimDist > reach0 * 0.78f)
                    {
                        float w = Mathf.SmoothStep(0f, 1f, arm.Weight);
                        Vector3 prelimDirModel = _model.InverseTransformDirection(prelimVec / prelimDist);
                        float fwdFactor = Mathf.Clamp(prelimDirModel.z, 0f, 1f);
                        float stretch = Mathf.Clamp01((prelimDist - reach0 * 0.78f) / (reach0 * 0.35f)) * w;
                        torsoPitch = fwdFactor * 4.0f * stretch;
                        // Negative yaw around +Y rotates +X (right shoulder) forward toward +Z
                        torsoYaw = -arm.Side * fwdFactor * 5.5f * stretch;
                    }
                }
            }
        }

        // Relative gestures target the wrist, while the Synty palm and fingers extend
        // well past it. Keep the approach in front of the posed head, including
        // during interpolation from the resting hand. World grips stay locked.
        private Vector3 ClearFace(Vector3 wrist)
        {
            if (_head == null) return wrist;
            Vector3 d = _model.InverseTransformDirection(wrist - _head.position);
            float side = Mathf.InverseLerp(0.33f, 0.16f, Mathf.Abs(d.x));
            float height = Mathf.InverseLerp(-0.54f, -0.31f, d.y) * Mathf.InverseLerp(0.42f, 0.25f, d.y);
            float clearance = Mathf.Lerp(0.228f, 0.205f, Mathf.InverseLerp(0.10f, 0.26f, Mathf.Abs(d.x)));
            return wrist + _model.forward * (Mathf.Max(0f, clearance - d.z) * side * height);
        }

        private void SolveArmKinematics(Arm arm)
        {
            if (!arm.Usable) return;
            if (RestoreBind)
            {
                if (arm.Clavicle != null) arm.Clavicle.localRotation = arm.ClavicleBind;
                arm.Upper.localRotation = arm.UpperBind;
                arm.Lower.localRotation = arm.LowerBind;
                arm.Hand.localRotation = arm.HandBind;
            }

            if (arm.Weight <= 0.001f)
                return;

            float w = Mathf.SmoothStep(0f, 1f, arm.Weight);

            // Snapshot locomotion-posed local rotations, then solve analytical IK from clean bind A-pose
            // so locomotion arm-swing / seated forearm yaw never leaks spherical holonomy twist into IK hands.
            Quaternion locoUpper = arm.Upper.localRotation;
            Quaternion locoLower = arm.Lower.localRotation;
            Quaternion locoHand = arm.Hand.localRotation;

            arm.Upper.localRotation = arm.UpperBind;
            arm.Lower.localRotation = arm.LowerBind;

            Vector3 a0 = arm.Upper.position;
            float reach0 = Vector3.Distance(a0, arm.Lower.position) + Vector3.Distance(arm.Lower.position, arm.Hand.position);
            if (reach0 < 1e-4f)
            {
                arm.Upper.localRotation = locoUpper;
                arm.Lower.localRotation = locoLower;
                return;
            }

            Vector3 prelimWorld = arm.SmoothedRelative
                ? a0 + _root.right * (arm.Side * arm.Smoothed.x * reach0)
                     + _root.up * (arm.Smoothed.y * reach0)
                     + _root.forward * (arm.Smoothed.z * reach0)
                : _root.TransformPoint(arm.Smoothed);

            Vector3 prelimVec = prelimWorld - a0;
            float prelimDist = prelimVec.magnitude;
            Vector3 prelimDirModel = prelimDist > 1e-5f
                ? _model.InverseTransformDirection(prelimVec / prelimDist)
                : Vector3.forward;

            if (arm.Clavicle != null)
            {
                float elevLift = Mathf.Clamp(prelimDirModel.y, -0.2f, 1f) * 14f + _emoteShrugLift * 18f;
                float fwdProtract = Mathf.Clamp(prelimDirModel.z, 0f, 1f) * 7f;
                var clavAdd = new AvatarPoseMath.BoneEuler(
                    -fwdProtract * 0.4f * w,
                    -arm.Side * fwdProtract * w,
                    arm.Side * elevLift * w);
                ApplyAdditiveCalibrated(arm.Clavicle, arm.ClavModelToBone, arm.ClavBoneToModel, in clavAdd);
            }

            Vector3 a = arm.Upper.position;
            Vector3 b = arm.Lower.position;
            Vector3 c = arm.Hand.position;
            float upperLen = Vector3.Distance(a, b);
            float lowerLen = Vector3.Distance(b, c);
            if (upperLen < 1e-4f || lowerLen < 1e-4f)
            {
                arm.Upper.localRotation = locoUpper;
                arm.Lower.localRotation = locoLower;
                return;
            }

            float reach = upperLen + lowerLen;
            Vector3 target = arm.SmoothedRelative
                ? a + _root.right * (arm.Side * arm.Smoothed.x * reach)
                    + _root.up * (arm.Smoothed.y * reach)
                    + _root.forward * (arm.Smoothed.z * reach)
                : _root.TransformPoint(arm.Smoothed);

            if (arm.SmoothedRelative) target = ClearFace(target);
            Vector3 toTarget = target - a;
            float minDist = Mathf.Min(reach * 0.95f, Mathf.Max(reach * 0.16f, Mathf.Abs(upperLen - lowerLen) + 0.02f));
            float dist = Mathf.Clamp(toTarget.magnitude, minDist, reach * 0.997f);
            Vector3 dir = toTarget.sqrMagnitude > 1e-8f ? toTarget.normalized : _model.forward;
            arm.LastSolvedTargetWorld = a + dir * dist;

            float cosA = Mathf.Clamp((upperLen * upperLen + dist * dist - lowerLen * lowerLen) / (2f * upperLen * dist), -1f, 1f);
            float sinA = Mathf.Sqrt(Mathf.Max(0f, 1f - cosA * cosA));

            Vector3 localDir = _model.InverseTransformDirection(dir);
            AvatarPoseMath.Vec3 poleModel = AvatarPoseMath.ComputeAdaptiveArmPole(arm.Side, localDir.x, localDir.y, localDir.z);
            Vector3 hint = _model.TransformDirection(new Vector3(poleModel.X, poleModel.Y, poleModel.Z));
            Vector3 pole = Vector3.ProjectOnPlane(hint, dir);
            if (pole.sqrMagnitude < 1e-6f) pole = Vector3.ProjectOnPlane(_model.right * arm.Side, dir);
            if (pole.sqrMagnitude < 1e-6f)
            {
                arm.Upper.localRotation = locoUpper;
                arm.Lower.localRotation = locoLower;
                return;
            }
            pole.Normalize();

            Vector3 elbow = a + dir * (upperLen * cosA) + pole * (upperLen * sinA);
            Vector3 hand = a + dir * dist;

            Quaternion ikUpperLocal;
            Quaternion ikLowerLocal;
            float forePronationDeg = 0f;

            if (arm.HasPlaneFrames)
            {
                Vector3 uDir = (dir * cosA + pole * sinA).normalized;
                Vector3 uBack = (-dir * sinA + pole * cosA).normalized;

                float cosB = (dist - upperLen * cosA) / lowerLen;
                float sinB = (upperLen * sinA) / lowerLen;
                Vector3 lDir = (dir * cosB - pole * sinB).normalized;
                Vector3 lBack = (dir * sinB + pole * cosB).normalized;

                arm.Upper.rotation = Quaternion.LookRotation(uDir, uBack) * arm.UpperFrameInv;
                ikUpperLocal = arm.Upper.localRotation;

                Quaternion lowerWorld = Quaternion.LookRotation(lDir, lBack) * arm.LowerFrameInv;
                if (arm.EffectiveHasWrist && Mathf.Abs(arm.EffectiveWrist.Yaw) > 0.01f)
                {
                    // Distribute ~62% of pronation/supination along the forearm axis so low-poly
                    // wrists stay smooth instead of pinching or splaying awkwardly.
                    forePronationDeg = Mathf.Clamp(arm.EffectiveWrist.Yaw * 0.62f, -55f, 55f);
                    lowerWorld = Quaternion.AngleAxis(-forePronationDeg, lDir) * lowerWorld;
                }
                arm.Lower.rotation = lowerWorld;
                ikLowerLocal = arm.Lower.localRotation;
            }
            else
            {
                arm.Upper.rotation = Quaternion.FromToRotation(b - a, elbow - a) * arm.Upper.rotation;
                ikUpperLocal = arm.Upper.localRotation;

                b = arm.Lower.position;
                c = arm.Hand.position;
                arm.Lower.rotation = Quaternion.FromToRotation(c - b, hand - b) * arm.Lower.rotation;
                ikLowerLocal = arm.Lower.localRotation;
            }

            arm.Upper.localRotation = Quaternion.Slerp(locoUpper, ikUpperLocal, w);
            arm.Lower.localRotation = Quaternion.Slerp(locoLower, ikLowerLocal, w);

            if (arm.Hand != null)
            {
                Quaternion ikHandLocal = arm.HandBind;
                if (arm.EffectiveHasWrist)
                {
                    float wristYaw = arm.EffectiveWrist.Yaw - forePronationDeg;
                    Quaternion modelDelta = Quaternion.Euler(arm.EffectiveWrist.Pitch, wristYaw, arm.EffectiveWrist.Roll);
                    Quaternion localDelta = arm.HandModelToBone * modelDelta * arm.HandBoneToModel;
                    ikHandLocal = arm.HandBind * localDelta;
                }
                arm.Hand.localRotation = Quaternion.Slerp(locoHand, ikHandLocal, w);
            }
        }

        private static void ApplyAdditiveCalibrated(
            Transform bone,
            Quaternion modelToBone,
            Quaternion boneToModel,
            in AvatarPoseMath.BoneEuler add)
        {
            if (bone == null) return;
            if (Mathf.Abs(add.Pitch) < 1e-3f && Mathf.Abs(add.Yaw) < 1e-3f && Mathf.Abs(add.Roll) < 1e-3f)
                return;
            Quaternion modelDelta = Quaternion.Euler(add.Pitch, add.Yaw, add.Roll);
            Quaternion localDelta = modelToBone * modelDelta * boneToModel;
            bone.localRotation = bone.localRotation * localDelta;
        }
    }
}
