using UnityEngine;

namespace SailwindCoop.Sync
{
    public sealed partial class PlayerSync
    {
        /// <summary>
        /// Процедурная походка, посадка, наклон и дыхание для игрового NPC-скина: у NPC нет Animator-контроллера,
        /// поэтому каждый кадр кости сбрасываются в bind-позу и поворачиваются процедурно. Имена костей — Synty-риг.
        /// </summary>
        internal sealed class NpcLocomotionDriver : MonoBehaviour
        {
            /// <summary>Желаемая скорость походки, м/с (0 = стоим). Задаёт PlayerSync каждый кадр.</summary>
            public float TargetSpeedMps;
            public float TargetCrouch;
            public float TargetSit;
            public float TargetSitLedge;
            public float TargetLeanBack;
            public float TargetLeanRail;
            public float TargetChartLean;
            public float TargetDrunk;
            public float PhaseOffset;
            public float TargetTurn;
            public float TargetPitch;
            public float TargetYaw;
            public float VoicePitch;
            public float VoiceRoll;
            public float VoiceYaw;
            public bool Ready { get; private set; }

            private float _speed;
            private float _phase;
            private float _crouch, _sit, _sitLedge, _leanBack, _leanRail, _chartLean, _drunk, _turn, _pitch, _yaw;
            private Transform _neck, _head;
            private Quaternion _qNeck, _qHead;
            private float _crouchDepthY;
            public float CrouchOffsetY => -_crouchDepthY * (1f - Mathf.Cos(60f * Mathf.Deg2Rad * (_crouch * (1f - Mathf.Clamp01(_sit + _leanBack + _leanRail)))));
            public float SitOffsetY => -_crouchDepthY * 0.88f * Mathf.SmoothStep(0f, 1f, _sit)
                                       - 0.04f * Mathf.SmoothStep(0f, 1f, _leanBack)
                                       - 0.06f * Mathf.SmoothStep(0f, 1f, _leanRail);
            private Transform _spine, _legL, _legR, _kneeL, _kneeR, _footL, _footR, _armL, _armR, _elbowL, _elbowR;
            private Quaternion _qSpine, _qLegL, _qLegR, _qKneeL, _qKneeR, _qFootL, _qFootR, _qArmL, _qArmR, _qElbowL, _qElbowR;

            public void Setup()
            {
                _spine = Find(transform, "Spine_01");
                _neck = Find(transform, "Neck");
                _head = Find(transform, "Head");
                _legL = Find(transform, "UpperLeg_L"); _legR = Find(transform, "UpperLeg_R");
                _kneeL = Find(transform, "LowerLeg_L"); _kneeR = Find(transform, "LowerLeg_R");
                _footL = Find(transform, "Foot_L"); _footR = Find(transform, "Foot_R");
                _armL = Find(transform, "Shoulder_L"); _armR = Find(transform, "Shoulder_R");
                _elbowL = Find(transform, "Elbow_L"); _elbowR = Find(transform, "Elbow_R");
                if (_legL != null && _legR != null && _kneeL != null && _kneeR != null)
                {
                    float thighLength = (Vector3.Distance(_legL.position, _kneeL.position) +
                        Vector3.Distance(_legR.position, _kneeR.position)) * 0.5f;
                    _crouchDepthY = transform.parent.InverseTransformVector(transform.up * (2f * thighLength)).magnitude;
                }

                if (_spine != null) _qSpine = _spine.localRotation;
                if (_neck != null) _qNeck = _neck.localRotation;
                if (_head != null) _qHead = _head.localRotation;
                if (_legL != null) _qLegL = _legL.localRotation;
                if (_legR != null) _qLegR = _legR.localRotation;
                if (_kneeL != null) _qKneeL = _kneeL.localRotation;
                if (_kneeR != null) _qKneeR = _kneeR.localRotation;
                if (_footL != null) _qFootL = _footL.localRotation;
                if (_footR != null) _qFootR = _footR.localRotation;
                if (_armL != null) _qArmL = _armL.localRotation;
                if (_armR != null) _qArmR = _armR.localRotation;
                if (_elbowL != null) _qElbowL = _elbowL.localRotation;
                if (_elbowR != null) _qElbowR = _elbowR.localRotation;

                Ready = _legL != null && _legR != null; // минимум для походки — ноги
            }

            public void SnapToTargets()
            {
                _speed = TargetSpeedMps;
                _crouch = TargetCrouch;
                _sit = TargetSit;
                _sitLedge = TargetSitLedge;
                _leanBack = TargetLeanBack;
                _leanRail = TargetLeanRail;
                _chartLean = TargetChartLean;
                _drunk = TargetDrunk;
                _turn = TargetTurn;
                _pitch = TargetPitch;
                _yaw = TargetYaw;
            }

            public void Step()
            {
                if (!Ready) return;

                const float WalkFullSpeed = 1.4f;  // м/с полной амплитуды шага
                const float StrideRadPerM = 4.2f;  // фаза шага на метр пути (каденс)
                const float LegAmp = 28f;          // размах бедра, град
                const float KneeAmp = 40f;         // сгиб колена (однонаправленный), град
                const float KneePhase = 1.1f;      // сдвиг сгиба колена внутри шага, рад
                const float ArmAmp = 22f;          // размах руки, град
                const float ElbowAmp = 16f;        // сгиб локтя, град
                const float BreatheAmp = 2.2f;     // «дыхание» позвоночника, град
                const float BreatheHz = 0.22f;     // вдохов в секунду

                float dt = Mathf.Max(Time.deltaTime, 1e-4f);
                float poseDt = Mathf.Max(Time.deltaTime > 0f ? Time.deltaTime : Mathf.Min(Time.unscaledDeltaTime, 0.1f), 1e-4f);
                _speed = Mathf.Lerp(_speed, TargetSpeedMps, 1f - Mathf.Exp(-8f * dt));
                float poseBlend = 1f - Mathf.Exp(-10f * poseDt);
                _crouch = Mathf.Lerp(_crouch, TargetCrouch, poseBlend);
                _sit = Mathf.Lerp(_sit, TargetSit, poseBlend);
                _sitLedge = Mathf.Lerp(_sitLedge, TargetSitLedge, poseBlend);
                _leanBack = Mathf.Lerp(_leanBack, TargetLeanBack, poseBlend);
                _leanRail = Mathf.Lerp(_leanRail, TargetLeanRail, poseBlend);
                _chartLean = Mathf.Lerp(_chartLean, TargetChartLean, poseBlend);
                _drunk = Mathf.Lerp(_drunk, TargetDrunk, 1f - Mathf.Exp(-4f * poseDt));
                _turn = Mathf.Lerp(_turn, TargetTurn, poseBlend);
                _pitch = Mathf.Lerp(_pitch, TargetPitch, poseBlend);
                _yaw = Mathf.Lerp(_yaw, TargetYaw, poseBlend);
                float poseSuppression = Mathf.Clamp01(_sit + _leanBack + _leanRail);
                float blend = Mathf.Clamp01(_speed / WalkFullSpeed) * (1f - poseSuppression);
                // Ограничиваем каденс бега; реальная скорость остаётся независимой от хода лодки.
                _phase = Mathf.Repeat(_phase + Mathf.Min(_speed, 3.5f) * StrideRadPerM * dt, 2f * Mathf.PI);
                float crouchEff = _crouch * (1f - poseSuppression);
                float sitSmooth = Mathf.SmoothStep(0f, 1f, _sit);
                float lb = Mathf.SmoothStep(0f, 1f, _leanBack);
                float lr = Mathf.SmoothStep(0f, 1f, _leanRail);
                float stride = blend * Mathf.Lerp(1f, 0.55f, crouchEff);

                float s = Mathf.Sin(_phase);
                float sOpp = Mathf.Sin(_phase + Mathf.PI);

                Swing(_legL, _qLegL, Vector3.up, 0f);
                Swing(_legR, _qLegR, Vector3.up, 0f);
                _legL.Rotate(transform.right, LegAmp * stride * s, Space.World);
                _legR.Rotate(transform.right, LegAmp * stride * sOpp, Space.World);
                Swing(_kneeL, _qKneeL, Vector3.back, 0f);
                Swing(_kneeR, _qKneeR, Vector3.back, 0f);
                if (_kneeL != null) _kneeL.Rotate(transform.right, KneeAmp * stride * Mathf.Max(0f, Mathf.Sin(_phase + KneePhase)), Space.World);
                if (_kneeR != null) _kneeR.Rotate(transform.right, KneeAmp * stride * Mathf.Max(0f, Mathf.Sin(_phase + Mathf.PI + KneePhase)), Space.World);
                if (_footL != null) _footL.localRotation = _qFootL;
                if (_footR != null) _footR.localRotation = _qFootR;

                // Сгибаем в сагиттальной плоскости модели, независимо от локальных осей Synty.
                float leftPitch = Mathf.Lerp(-94f, -88f, _sitLedge) * sitSmooth;
                float rightPitch = Mathf.Lerp(-126f, -88f, _sitLedge) * sitSmooth;
                float leftYaw = Mathf.Lerp(-16f, -7f, _sitLedge) * sitSmooth;
                float rightYaw = Mathf.Lerp(18f, 7f, _sitLedge) * sitSmooth;
                float leftKnee = Mathf.Lerp(12f, 92f, _sitLedge) * sitSmooth;
                float rightKnee = Mathf.Lerp(82f, 92f, _sitLedge) * sitSmooth;
                float leftFoot = Mathf.Lerp(-10f, 12f, _sitLedge) * sitSmooth;
                float rightFoot = Mathf.Lerp(44f, 12f, _sitLedge) * sitSmooth;

                _legL.Rotate(transform.right, -60f * crouchEff + leftPitch, Space.World);
                _legR.Rotate(transform.right, -60f * crouchEff + rightPitch, Space.World);
                if (Mathf.Abs(leftYaw) > 0.01f) _legL.Rotate(transform.up, leftYaw, Space.World);
                if (Mathf.Abs(rightYaw) > 0.01f) _legR.Rotate(transform.up, rightYaw, Space.World);
                Vector3 axisL = Mathf.Abs(leftYaw) > 0.01f ? Quaternion.AngleAxis(leftYaw, transform.up) * transform.right : transform.right;
                Vector3 axisR = Mathf.Abs(rightYaw) > 0.01f ? Quaternion.AngleAxis(rightYaw, transform.up) * transform.right : transform.right;
                if (_kneeL != null) _kneeL.Rotate(axisL, 120f * crouchEff + leftKnee, Space.World);
                if (_kneeR != null) _kneeR.Rotate(axisR, 120f * crouchEff + rightKnee, Space.World);
                if (_footL != null && Mathf.Abs(leftFoot) > 0.01f) _footL.Rotate(axisL, leftFoot, Space.World);
                if (_footR != null && Mathf.Abs(rightFoot) > 0.01f) _footR.Rotate(axisR, rightFoot, Space.World);

                Swing(_armL, _qArmL, Vector3.down, ArmAmp * blend * sOpp);
                Swing(_armR, _qArmR, Vector3.down, ArmAmp * blend * s);
                Swing(_elbowL, _qElbowL, Vector3.down, ElbowAmp * blend * (0.5f + 0.5f * sOpp));
                Swing(_elbowR, _qElbowR, Vector3.down, ElbowAmp * blend * (0.5f + 0.5f * s));
                if (sitSmooth > 0.001f)
                {
                    if (_armL != null) _armL.Rotate(transform.right, -22f * sitSmooth, Space.World);
                    if (_armR != null) _armR.Rotate(transform.right, -22f * sitSmooth, Space.World);
                    if (_elbowL != null) _elbowL.Rotate(transform.right, -32f * sitSmooth, Space.World);
                    if (_elbowR != null) _elbowR.Rotate(transform.right, -32f * sitSmooth, Space.World);
                }
                ApplyLeanLimbs(transform.right, lb, lr, _legL, _legR, _kneeL, _kneeR, _armL, _armR, _elbowL, _elbowR);

                ComputeDrunkSway(_drunk, PhaseOffset, out float swayRoll, out float swayPitch, out float swayYaw);
                Swing(_spine, _qSpine, Vector3.forward, Mathf.Sin(Time.time * BreatheHz * 2f * Mathf.PI) * BreatheAmp);
                // Оси модели, а не локальные оси костей: у Synty они различаются.
                if (_spine != null)
                {
                    _spine.Rotate(transform.right, 15f * crouchEff + Mathf.Lerp(-7f, -3f, _sitLedge) * sitSmooth + LeanSpinePitch(lb, lr) + 18f * _chartLean + swayPitch - _pitch * 0.25f, Space.World);
                    _spine.Rotate(transform.up, _turn * 8f + _yaw * 0.2f + swayYaw, Space.World);
                    if (Mathf.Abs(swayRoll) > 0.01f) _spine.Rotate(transform.forward, swayRoll, Space.World);
                }
                Swing(_neck, _qNeck, Vector3.up, 0f);
                if (_neck != null)
                {
                    bool inheritsLean = _spine != null && _neck.IsChildOf(_spine);
                    _neck.Rotate(transform.right, -_pitch * 0.35f - (inheritsLean ? 15f * crouchEff : 0f), Space.World);
                    _neck.Rotate(transform.up, _yaw * 0.4f, Space.World);
                }
                Swing(_head, _qHead, Vector3.up, 0f);
                if (_head != null)
                {
                    bool inheritsLean = _spine != null && _head.IsChildOf(_spine);
                    bool inheritsCorrection = _neck != null && _head.IsChildOf(_neck) && _spine != null && _neck.IsChildOf(_spine);
                    _head.Rotate(transform.right, -_pitch * 0.4f - (inheritsLean && !inheritsCorrection ? 15f * crouchEff : 0f), Space.World);
                    _head.Rotate(transform.up, _yaw * 0.4f, Space.World);
                    if (Mathf.Abs(swayRoll) > 0.01f) _head.Rotate(transform.forward, -swayRoll * 0.25f, Space.World);
                }
                if (Mathf.Abs(VoicePitch) > 0.01f || Mathf.Abs(VoiceRoll) > 0.01f || Mathf.Abs(VoiceYaw) > 0.01f)
                {
                    float totalHeadYaw = _turn * 8f + _yaw + swayYaw;
                    Quaternion voiceYawRot = Mathf.Abs(totalHeadYaw) > 0.1f ? Quaternion.AngleAxis(totalHeadYaw, transform.up) : Quaternion.identity;
                    Vector3 voiceRight = voiceYawRot * transform.right;
                    Vector3 voiceFwd = voiceYawRot * transform.forward;
                    if (_neck != null)
                    {
                        float neckShare = _head != null ? 0.35f : 1f;
                        _neck.Rotate(voiceRight, VoicePitch * neckShare, Space.World);
                        _neck.Rotate(transform.up, VoiceYaw * neckShare, Space.World);
                    }
                    if (_head != null)
                    {
                        float headShare = _neck != null ? 0.65f : 1f;
                        _head.Rotate(voiceRight, VoicePitch * headShare, Space.World);
                        _head.Rotate(transform.up, VoiceYaw * headShare, Space.World);
                        _head.Rotate(voiceFwd, VoiceRoll, Space.World);
                    }
                }
            }

            private static float LeanSpinePitch(float lb, float lr) => -11f * lb + 18f * lr;

            private static void ApplyLeanLimbs(
                Vector3 right,
                float lb,
                float lr,
                Transform legL, Transform legR,
                Transform kneeL, Transform kneeR,
                Transform armL, Transform armR,
                Transform elbowL, Transform elbowR)
            {
                if (lb > 0.001f)
                {
                    if (legL != null) legL.Rotate(right, -6f * lb, Space.World);
                    if (kneeL != null) kneeL.Rotate(right, 10f * lb, Space.World);
                    if (legR != null) legR.Rotate(right, 8f * lb, Space.World);
                    if (kneeR != null) kneeR.Rotate(right, 22f * lb, Space.World);
                    if (armL != null) armL.Rotate(right, 6f * lb, Space.World);
                    if (armR != null) armR.Rotate(right, 6f * lb, Space.World);
                    if (elbowL != null) elbowL.Rotate(right, -18f * lb, Space.World);
                    if (elbowR != null) elbowR.Rotate(right, -18f * lb, Space.World);
                }

                if (lr > 0.001f)
                {
                    if (legL != null) legL.Rotate(right, 8f * lr, Space.World);
                    if (kneeL != null) kneeL.Rotate(right, 12f * lr, Space.World);
                    if (legR != null) legR.Rotate(right, 5f * lr, Space.World);
                    if (kneeR != null) kneeR.Rotate(right, 10f * lr, Space.World);
                    if (armL != null) armL.Rotate(right, -34f * lr, Space.World);
                    if (armR != null) armR.Rotate(right, -34f * lr, Space.World);
                    if (elbowL != null) elbowL.Rotate(right, -55f * lr, Space.World);
                    if (elbowR != null) elbowR.Rotate(right, -55f * lr, Space.World);
                }
            }

            private static void ComputeDrunkSway(float drunk, float phaseOffset, out float roll, out float pitch, out float yaw)
            {
                if (drunk <= 0.01f)
                {
                    roll = 0f;
                    pitch = 0f;
                    yaw = 0f;
                    return;
                }
                float t = Time.time * 2.1f + phaseOffset;
                roll = (Mathf.Sin(t) + 0.45f * Mathf.Sin(t * 1.7f + 0.8f)) * 5.2f * drunk;
                pitch = Mathf.Sin(t * 0.78f + 1.1f) * 3.8f * drunk;
                yaw = Mathf.Sin(t * 0.55f + 2.3f) * 3.2f * drunk;
            }

            private static void Swing(Transform t, Quaternion bind, Vector3 axis, float deg)
            {
                if (t == null) return;
                t.localRotation = bind; // сброс в bind-позу, затем добавка — без накопления
                t.Rotate(axis, deg, Space.Self);
            }

            private static Transform Find(Transform root, string name)
            {
                if (root.name == name) return root;
                for (int i = 0; i < root.childCount; i++)
                {
                    var r = Find(root.GetChild(i), name);
                    if (r != null) return r;
                }
                return null;
            }
        }

        private sealed class AvatarVisualOffsetDriver : MonoBehaviour
        {
            public float OffsetY;
            public NpcLocomotionDriver NpcLoco;

            // Лёжа: точка головы и направление к ногам в кадре корня аватара. «Верх» — палуба
            // лодки, на которой лежит игрок, или мир (LieUp == null).
            public bool Lying;
            public bool Sitting;
            public SitGeometry.LeanMode LeanMode;
            public Vector3 LieHead, LieDir;
            public Transform LieUp;

            private const float LieBlendSeconds = 0.6f;
            private const float SitBlendSeconds = 0.30f;
            /// <summary>Насколько центр головы ниже глаз лежащего игрока, м.</summary>
            private const float LieDrop = 0.1f;
            private float _lie;               // 0 — стоит, 1 — лежит
            private float _sitBlend;
            private float _leanBackBlend;
            private float _leanRailBlend;
            private float _headHeight = -1f;  // от пивота модели до головы вдоль её оси, м

            public bool IsStandingUpright =>
                !Lying && !Sitting &&
                _lie <= 0.001f && _sitBlend <= 0.001f &&
                _leanBackBlend <= 0.001f && _leanRailBlend <= 0.001f &&
                (NpcLoco == null || (Mathf.Abs(NpcLoco.CrouchOffsetY) <= 0.005f && Mathf.Abs(NpcLoco.SitOffsetY) <= 0.005f));

            public void SnapToTargets()
            {
                bool activePose = Sitting && !Lying;
                _sitBlend = activePose && LeanMode == SitGeometry.LeanMode.None ? 1f : 0f;
                _leanBackBlend = activePose && LeanMode == SitGeometry.LeanMode.Back ? 1f : 0f;
                _leanRailBlend = activePose && LeanMode == SitGeometry.LeanMode.Rail ? 1f : 0f;
                _lie = Lying ? 1f : 0f;
            }

            public void Step()
            {
                bool activePose = Sitting && !Lying;
                _sitBlend = Mathf.MoveTowards(_sitBlend, activePose && LeanMode == SitGeometry.LeanMode.None ? 1f : 0f, Time.unscaledDeltaTime / SitBlendSeconds);
                _leanBackBlend = Mathf.MoveTowards(_leanBackBlend, activePose && LeanMode == SitGeometry.LeanMode.Back ? 1f : 0f, Time.unscaledDeltaTime / SitBlendSeconds);
                _leanRailBlend = Mathf.MoveTowards(_leanRailBlend, activePose && LeanMode == SitGeometry.LeanMode.Rail ? 1f : 0f, Time.unscaledDeltaTime / SitBlendSeconds);
                float sitY = (NpcLoco != null && NpcLoco.Ready)
                    ? NpcLoco.SitOffsetY
                    : (-0.78f * Mathf.SmoothStep(0f, 1f, _sitBlend)
                       - 0.04f * Mathf.SmoothStep(0f, 1f, _leanBackBlend)
                       - 0.06f * Mathf.SmoothStep(0f, 1f, _leanRailBlend));
                float crouchY = (NpcLoco != null && NpcLoco.Ready) ? NpcLoco.CrouchOffsetY : 0f;
                transform.localPosition = new Vector3(0f, OffsetY + crouchY + sitY, 0f);
                transform.localRotation = Quaternion.identity;

                _lie = Mathf.MoveTowards(_lie, Lying ? 1f : 0f, Time.unscaledDeltaTime / LieBlendSeconds);
                Transform root = transform.parent;
                if (_lie <= 0f || root == null) return;
                // Модель только что поставлена стоя — рост меряется в этой позе, один раз.
                if (_headHeight < 0f) _headHeight = MeasureHeadHeight();

                Vector3 up = LieUp != null ? LieUp.up : Vector3.up;
                Vector3 feet = Vector3.ProjectOnPlane(root.rotation * LieDir, up);
                if (feet.sqrMagnitude < 1e-4f) feet = Vector3.ProjectOnPlane(root.forward, up);
                if (feet.sqrMagnitude < 1e-4f) return;
                feet.Normalize();

                // На спине: лицо вверх, макушка — против направления к ногам.
                Quaternion rot = Quaternion.LookRotation(up, -feet);
                Vector3 head = root.position + root.rotation * LieHead;
                Vector3 pos = head - up * LieDrop + feet * _headHeight;
                float t = Mathf.SmoothStep(0f, 1f, _lie);
                transform.position = Vector3.Lerp(transform.position, pos, t);
                transform.rotation = Quaternion.Slerp(transform.rotation, rot, t);
            }

            private float MeasureHeadHeight()
            {
                Transform head = FindBone(transform, "Head");
                float height = head != null ? Vector3.Dot(head.position - transform.position, transform.up) : 0f;
                return height > 0.3f ? height : 1.5f * transform.lossyScale.y;
            }

            private static Transform FindBone(Transform root, string name)
            {
                if (root.name == name) return root;
                for (int i = 0; i < root.childCount; i++)
                {
                    Transform found = FindBone(root.GetChild(i), name);
                    if (found != null) return found;
                }
                return null;
            }
        }

        /// <summary>
        /// Единственный LateUpdate аватара. Порядок шагов важен и поэтому задан явно, а не оставлен
        /// порядку компонентов: положение модели → кости походки/взгляда → приборы → IK рук поверх них.
        /// </summary>
        [DefaultExecutionOrder(100)]
        private sealed class AvatarRigDriver : MonoBehaviour
        {
            public AvatarVisualOffsetDriver Offset;
            public NpcLocomotionDriver Loco;
            public AvatarArmIk Ik;               // null, пока у модели не найдены кости рук

            public uint NetId;
            public AvatarBodyEffects BodyEffects;
            public Transform HeadTransform;
            public Quaternion HeadWorldRot = Quaternion.identity;
            public bool Lying;
            public bool EmoteActive;

            private void LateUpdate()
            {
                if (Offset != null) Offset.Step();
                if (Loco != null) Loco.Step();
                if (BodyEffects != null)
                {
                    Transform root = transform.parent != null ? transform.parent : transform;
                    BodyEffects.LateTickHeldItems(NetId, root, HeadTransform, HeadWorldRot, Ik, Lying, EmoteActive);
                }
                if (Ik != null) Ik.Solve();
            }
        }
    }
}
