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
        public Vector3 RightWorld, LeftWorld;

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
            _reachAnchor = null;
        }

        /// <param name="bodyPos">Local player world position (render frame).</param>
        /// <param name="bodyRot">Visual body world rotation (<c>sitWorldRot</c> when seated, else player rotation).</param>
        public void Sample(Vector3 bodyPos, Quaternion bodyRot)
        {
            HasRight = HasLeft = false;
            try { SampleHands(bodyPos, bodyRot); }
            catch (System.Exception e)
            {
                HasRight = HasLeft = false;
                Plugin.Logger.LogWarning("[PlayerHands] failed to sample player hands: " + e.Message);
            }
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

            PickupableItem item = rightItem ?? leftItem;
            bool heldByLeftOnly = rightItem == null && leftItem != null;
            if (button != null && ((rightItem != null && button == rightItem) || (leftItem != null && button == leftItem)))
                button = null;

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
            else if (item != null)
            {
                Vector3 p = item.transform.position;
                if (item.big)
                {
                    Vector3 baseHold = p - up * 0.04f - fwd * 0.03f;
                    RightWorld = baseHold + side * BigItemHalfGrip;
                    LeftWorld = baseHold - side * BigItemHalfGrip;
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
                else if (item is ShipItemOar)
                {
                    // Oar shaft runs along item.transform.forward (+Z) toward the blade
                    Vector3 shaft = item.transform.forward;
                    RightWorld = p - shaft * 0.10f;
                    LeftWorld = p + shaft * 0.22f;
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
                SampleSteeringWheelGrips(bodyPos, side, up, fwd, wheel, out Vector3 wheelR, out Vector3 wheelL);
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
                SampleRotaryCrankGrips(side, winch, winch.rotHandle != null ? winch.rotHandle.transform : null,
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
                SampleRotaryCrankGrips(side, pump, null, PumpOrbitRadius, out Vector3 pumpR, out Vector3 pumpL);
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

            Vector3 grip = LocalColliderCenterWorld(button);
            if (item != null)
            {
                if (!HasLeft) { LeftWorld = grip; HasLeft = true; }
                else if (!HasRight) { RightWorld = grip; HasRight = true; }
                return;
            }

            RightWorld = grip;
            HasRight = true;
        }

        private void SampleSteeringWheelGrips(
            Vector3 bodyPos,
            Vector3 bodyRight,
            Vector3 bodyUp,
            Vector3 bodyFwd,
            GPButtonSteeringWheel wheel,
            out Vector3 rightWorld,
            out Vector3 leftWorld)
        {
            Transform wt = wheel.transform;
            Collider col = ResolveGripCollider(wheel);

            // GPButtonSteeringWheel rotates around local +X (wt.right is the wheel axle).
            Vector3 axle = wt.right;
            if (axle.sqrMagnitude < 1e-4f) axle = -bodyFwd;
            else axle.Normalize();
            if (Vector3.Dot(axle, bodyPos - wt.position) < 0f)
                axle = -axle; // point toward the helmsman

            Vector3 rimUp = Vector3.ProjectOnPlane(bodyUp, axle);
            if (rimUp.sqrMagnitude < 1e-4f) rimUp = Vector3.up;
            else rimUp.Normalize();

            Vector3 rimRight = Vector3.ProjectOnPlane(bodyRight, axle);
            if (rimRight.sqrMagnitude < 1e-4f) rimRight = Vector3.Cross(axle, rimUp).normalized;
            else rimRight.Normalize();

            MeasureLocalWheelGeometry(wt, col, axle, out Vector3 center, out float radius);

            Vector3 spoke = Vector3.ProjectOnPlane(wt.up, axle);
            float spokeDeg = spoke.sqrMagnitude > 1e-5f
                ? Mathf.Atan2(Vector3.Dot(spoke, rimRight), Vector3.Dot(spoke, rimUp)) * Mathf.Rad2Deg
                : 0f;

            if (!ReferenceEquals(_trackedWheel, wheel))
            {
                _trackedWheel = wheel;
                _lastWheelSpokeDeg = spokeDeg;
                _unwrappedWheelDeg = spokeDeg;
            }
            else
            {
                _unwrappedWheelDeg += Mathf.DeltaAngle(_lastWheelSpokeDeg, spokeDeg);
                _lastWheelSpokeDeg = spokeDeg;
                if (Mathf.Abs(_unwrappedWheelDeg) > WheelWrapPeriodDeg * 3f)
                    _unwrappedWheelDeg -= Mathf.Round(_unwrappedWheelDeg / WheelWrapPeriodDeg) * WheelWrapPeriodDeg;
            }

            AvatarPoseMath.ComputeWheelRimGrips(
                _unwrappedWheelDeg,
                out float rAngleDeg,
                out float lAngleDeg,
                out float rLiftM,
                out float lLiftM);

            float rRad = rAngleDeg * Mathf.Deg2Rad;
            float lRad = lAngleDeg * Mathf.Deg2Rad;
            rightWorld = center + (rimRight * Mathf.Sin(rRad) + rimUp * Mathf.Cos(rRad)) * radius + axle * rLiftM;
            leftWorld = center + (rimRight * Mathf.Sin(lRad) + rimUp * Mathf.Cos(lRad)) * radius + axle * lLiftM;
        }

        private static void MeasureLocalWheelGeometry(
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

            // Preserve axial depth offset of the wheel rim relative to shaft pivot without drifting off-axis
            center += axle * Vector3.Dot(colCenterWorld - center, axle);
        }

        private void SampleRotaryCrankGrips(
            Vector3 bodyRight,
            GoPointerButton button,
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
                Vector3 colCenter = LocalColliderCenterWorld(button);
                if (Vector3.ProjectOnPlane(colCenter - bt.position, axle).sqrMagnitude >= 0.0036f)
                    handleCenter = colCenter;
                else
                    handleCenter = bt.position + bt.up * fallbackOrbitRadius;
            }

            // Align span with visual bodyRight so left and right forearms never cross on port vs starboard winches
            Vector3 gripSpan = Vector3.Dot(axle, bodyRight) >= 0f ? axle : -axle;
            rightWorld = handleCenter + gripSpan * CrankHalfGrip;
            leftWorld = handleCenter - gripSpan * CrankHalfGrip;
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

        private Vector3 LocalColliderCenterWorld(GoPointerButton button)
        {
            Collider col = ResolveGripCollider(button);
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
            public Vector3 LastSolvedTargetWorld;

            public Vector3 Smoothed;
            public bool SmoothedRelative;
            public bool HasSmoothed;
            public float Weight;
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

        /// <summary>
        /// World-space displacement applied to the right hand by an item-carrying action overlay
        /// (e.g. bringing pipe/elixir to mouth), so remote 1-handed held props travel with the hand.
        /// </summary>
        public bool TryGetRightOverlayWorldShift(out Vector3 worldShift)
        {
            worldShift = Vector3.zero;
            if (!_right.Active || _right.TargetRelative ||
                (!_right.AppliedOverlayOverride && !_right.ReturningFromOverlayOverride) ||
                _right.Weight <= 0.001f || _root == null)
                return false;
            Vector3 baseWorld = _root.TransformPoint(_right.Target);
            worldShift = (_right.LastSolvedTargetWorld - baseWorld) * Mathf.SmoothStep(0f, 1f, _right.Weight);
            if (worldShift.sqrMagnitude <= 1e-6f)
            {
                _right.ReturningFromOverlayOverride = false;
                return false;
            }
            return true;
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
            AvatarPoseMath.BoneEuler wristEuler = default)
        {
            Arm arm = right ? _right : _left;
            arm.HasOverlay = false;
            arm.OverlayOverridesActive = false;
            arm.Active = active;
            if (!active)
            {
                arm.HasWrist = false;
                arm.ReturningFromOverlayOverride = false;
                return;
            }
            arm.TargetRelative = relative;
            arm.Target = target;
            arm.Smooth = smooth;
            arm.HasWrist = hasWrist;
            arm.WristEuler = wristEuler;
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
            arm.Weight = arm.Active ? 1f : 0f;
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
            }
            else if (!arm.Active || arm.TargetRelative)
            {
                arm.ReturningFromOverlayOverride = false;
            }

            if (advanceFilter)
                arm.Weight = Mathf.MoveTowards(arm.Weight, wantActive ? 1f : 0f, dt * 7.5f);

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
                else if (advanceFilter)
                {
                    float rate = effSmooth ? 16f : 42f;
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

            Vector3 toTarget = target - a;
            float dist = Mathf.Clamp(toTarget.magnitude, reach * 0.16f, reach * 0.997f);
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

            arm.Upper.rotation = Quaternion.FromToRotation(b - a, elbow - a) * arm.Upper.rotation;
            Quaternion ikUpperLocal = arm.Upper.localRotation;

            b = arm.Lower.position;
            c = arm.Hand.position;
            arm.Lower.rotation = Quaternion.FromToRotation(c - b, hand - b) * arm.Lower.rotation;
            Quaternion ikLowerLocal = arm.Lower.localRotation;

            arm.Upper.localRotation = Quaternion.Slerp(locoUpper, ikUpperLocal, w);
            arm.Lower.localRotation = Quaternion.Slerp(locoLower, ikLowerLocal, w);

            if (arm.Hand != null)
            {
                Quaternion ikHandLocal = arm.HandBind;
                if (arm.EffectiveHasWrist)
                {
                    Quaternion modelDelta = Quaternion.Euler(arm.EffectiveWrist.Pitch, arm.EffectiveWrist.Yaw, arm.EffectiveWrist.Roll);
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
