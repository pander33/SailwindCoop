using SailwindCoop.Avatar;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    public sealed partial class PlayerSync
    {
        // Outbound: send my pose

        internal bool TryCaptureOwnerFlightPose(out PlayerStateMsg pose)
        {
            PlayerStateMsg sample=null;
            _poseSender.Suspend(); // exact current sample, independent of idle send cadence
            SendLocalPose(0f,p=>sample=new PlayerStateMsg{NetId=p.NetId,Tick=p.Tick,Frame=p.Frame,BoatIndex=p.BoatIndex,
                Pos=p.Pos,Rot=p.Rot,HeadRot=p.HeadRot,Vel=p.Vel,PoseEpoch=p.PoseEpoch,PoseSequence=p.PoseSequence});
            pose=sample;return sample!=null;
        }
        internal void SendLocalPose(float unscaledDt,System.Action<PlayerStateMsg> captureOnly=null)
        {
            var ded = CoopBehaviour.Instance?.Dedicated;
            if (!CanSendLocalPose(ded)) return;
            if (ded.DirectTeleportPoseBlocked || GameState.currentlyLoading || CoopBehaviour.Instance?.Teleport?.JoiningCrewVessel == true ||
                (ded.SupportsNativeRescueV2 && (!GameState.playing || ded.HoldsNativeRescueWallet)))
            {
                _poseSender.Suspend();
                return;
            }
            if (!CoordSpace.Ready) return;

            EnsureLocalPlayer();
            if (_localPlayer == null) return;

            // Never stamp an old scene pose with the new evacuation epoch.
            var landing = ded.PendingPanelLanding;
            if (landing != null)
            {
                _poseSender.Suspend();
                if (!GameState.playing || GameState.loadingScenes > 0 || VesselRelocationRunner.IsRelocating) return;
                VesselRelocationRunner.StartPlayerOnlyRelocation(CoopBehaviour.Instance,
                    VesselRelocationRunner.FindRecoveryPortByIndex(landing.DestinationPortIndex),
                    null, landing.RealPos, destinationPortIndex: landing.DestinationPortIndex,
                    onDone: (ok, _) =>
                    {
                        // The runner's bounded scene wait can expire before the pier loads.
                        if (ok && GameState.loadingScenes == 0 && ReferenceEquals(ded.PendingPanelLanding, landing))
                            ded.PendingPanelLanding = null;
                    });
                return;
            }

            float interval = 1f / Mathf.Max(1, SnapshotHz);
            if (!_poseSender.CaptureDue(ded.SessionId, ded.PlayerPoseEpoch, unscaledDt, interval, out bool resetMotion))
                return;
            if (resetMotion)
            {
                _haveLast = _haveYaw = false;
                // A teleport invalidates the grace period for the previously latched deck.
                _lastLocalBoat = null;
                _lastLocalBoatIndex = BoatLocator.NoBoat;
                _lastLocalBoatEpoch = -1;
                _boatSurfaceValidUntil = 0f;
            }

            double captureTimeMs = _clock.LocalTimeMs;
            long tick = (long)System.Math.Round(captureTimeMs + _clock.OffsetMs);
            Transform pl = _localPlayer;
            Transform embarkedBoat = CurrentBoat();
            Transform boat = embarkedBoat;
            ushort boatIndex = BoatLocator.NoBoat;
            if (boat != null)
            {
                boatIndex = ResolveBoatIndex(boat);
                boat = BoatLocator.FindByIndex(boatIndex);
                if (boat == null || !SessionGateway.IsDedicatedKnownVessel(boatIndex))
                {
                    // WorldServer drops CoordFrame.Boat poses for untracked hulls (e.g. unpurchased
                    // showroom boats at harbors) because it has no VesselRecord to derive RealPos from.
                    // Send CoordFrame.World instead so other peers and voice/bubble routing stay live.
                    boatIndex = BoatLocator.NoBoat;
                    boat = null;
                }
            }
            bool sitting = PlayerSit.Instance?.Sitting == true;
            _lastLocalCrouch = sitting ? false : IsLocalCrouching();

            // On a boat: send pose in BOAT-LOCAL space — identical on both machines and
            // immune to floating origin. Otherwise fall back to origin-stable real space.
            CoordFrame frame;
            Vector3 pos;
            Quaternion rot;
            Quaternion headRot;
            bool detachedCam = false;
            try { detachedCam = CoopBehaviour.Instance?.AdminObservationActive == true || BoatCamera.on || FreeCamCompat.IsFreeCameraOn || FreeCamCompat.IsPhotoModeOpen; }
            catch { }
            Camera renderCamera = detachedCam ? null : PickRenderCamera();
            Quaternion bodyWorldRot = sitting && PlayerSit.Instance.TryGetBodyWorldRotation(embarkedBoat, out Quaternion sitWorldRot)
                ? sitWorldRot
                : pl.rotation;
            if (renderCamera != null)
            {
                _localFirstPersonHeadLocalRot = Quaternion.Inverse(pl.rotation) * renderCamera.transform.rotation;
                _hasLocalFirstPersonHeadRot = true;
            }
            Quaternion lookWorldRot = renderCamera != null
                ? renderCamera.transform.rotation
                : ResolveLocalHeadLookRotation(pl, bodyWorldRot, sitting);
            if (boat != null)
            {
                frame = CoordFrame.Boat;
                pos = boat.InverseTransformPoint(pl.position);
                rot = Quaternion.Inverse(boat.rotation) * bodyWorldRot;
                headRot = Quaternion.Inverse(boat.rotation) * lookWorldRot;
            }
            else
            {
                frame = CoordFrame.World;
                pos = CoordSpace.LocalToReal(pl.position);
                rot = bodyWorldRot;
                headRot = lookWorldRot;
            }

            // Velocity in the same frame (reset when the frame or the hull changes).
            Vector3 vel = Vector3.zero;
            if (_haveLast && _lastFrame == frame && _lastFrameBoat == boat)
            {
                float secs = (float)((captureTimeMs - _lastCaptureTimeMs) * 0.001);
                if (secs > 0.0001f) vel = (pos - _lastRealPos) / secs;
            }
            _lastRealPos = pos;
            _lastCaptureTimeMs = captureTimeMs;
            _lastFrame = frame;
            _lastFrameBoat = boat;
            _haveLast = true;

            // Походка/поворот меряются отдельно от позы — см. комментарий у PlayerStateMsg.
            bool hasLocalAnim = true;
            float moveSpeed = sitting ? 0f : LocalDeckSpeed(out hasLocalAnim);
            float turnRate = sitting ? 0f : LocalTurnRate(captureTimeMs, hasLocalAnim);

            _handProbe.Sample(pl.position, bodyWorldRot);
            byte hands = 0;
            byte sitFlags = 0;
            Vector3 handR = Vector3.zero, handL = Vector3.zero;
            if (_handProbe.HasRight && ToHandLocal(_handProbe.RightWorld, pl.position, bodyWorldRot, out handR))
                hands |= PlayerStateMsg.HandRight;
            if (_handProbe.HasLeft && ToHandLocal(_handProbe.LeftWorld, pl.position, bodyWorldRot, out handL))
                hands |= PlayerStateMsg.HandLeft;
            Vector3 lieHead, lieDir;
            if (LocalLying(boat, out lieHead, out lieDir)) hands |= PlayerStateMsg.Lying;
            if (sitting)
            {
                hands |= PlayerStateMsg.Sitting;
                var lean = PlayerSit.Instance.Lean;
                if (lean == SitGeometry.LeanMode.Back) sitFlags |= PlayerStateMsg.SitLeanBack;
                else if (lean == SitGeometry.LeanMode.Rail) sitFlags |= PlayerStateMsg.SitLeanRail;
                else if (PlayerSit.Instance.OnLedge) sitFlags |= PlayerStateMsg.SitLedge;
            }
            hands |= StepSounds.SampleLocal();

            if (_emote != EmoteId.None)
            {
                float emoteSecs = (tick - _emoteTick) / 1000f;
                bool localLying = (hands & PlayerStateMsg.Lying) != 0;
                bool localInWater = StepSignal.Swims(hands);
                bool localGrounded = IsLocalGroundedForEmote(sitting, localLying, hands);
                if (AvatarEmoteMath.ShouldCancelEmote(
                        _emote, emoteSecs, moveSpeed, sitting, _lastLocalCrouch, localLying, localInWater, localGrounded))
                    _emote = EmoteId.None;
            }

            int unsoldHeldPrefab = 0;
            Vector3 unsoldHeldPos = Vector3.zero;
            Quaternion unsoldHeldRot = Quaternion.identity;
            ShipItem heldShip = (_handProbe.RightHeldItem is ShipItem rShip && !rShip.sold) ? rShip
                : (_handProbe.LeftHeldItem is ShipItem lShip && !lShip.sold) ? lShip : null;
            if (heldShip != null)
            {
                var saveable = heldShip.GetComponent<SaveablePrefab>();
                if (saveable != null && saveable.prefabIndex > 0 &&
                    ToHandLocal(heldShip.transform.position, pl.position, bodyWorldRot, out Vector3 uPos))
                {
                    unsoldHeldPrefab = saveable.prefabIndex;
                    unsoldHeldPos = uPos;
                    Quaternion relRot = Quaternion.Inverse(bodyWorldRot) * heldShip.transform.rotation;
                    float rotLenSq = relRot.x * relRot.x + relRot.y * relRot.y + relRot.z * relRot.z + relRot.w * relRot.w;
                    unsoldHeldRot = rotLenSq > 1e-6f ? Quaternion.Normalize(relRot) : Quaternion.identity;
                }
            }

            var msg = _outboundPose;
            msg.NetId = SessionGateway.LocalNetId();
            msg.PoseEpoch = ded.PlayerPoseEpoch;
            msg.Frame = frame;
            msg.BoatIndex = boatIndex;
            msg.Pos = pos;
            msg.Rot = rot;
            msg.HeadRot = headRot;
            msg.Vel = vel;
            msg.Crouch = _lastLocalCrouch;
            msg.HasLocalAnim = hasLocalAnim;
            msg.MoveSpeed = moveSpeed;
            msg.TurnRate = turnRate;
            msg.Hands = hands;
            msg.SitFlags = sitFlags;
            msg.HandR = handR;
            msg.HandL = handL;
            msg.LieHead = lieHead;
            msg.LieDir = lieDir;
            msg.Emote = (byte)_emote;
            msg.EmoteTick = _emote != EmoteId.None ? _emoteTick : 0L;
            msg.Alcohol = GameState.playing ? (byte)Mathf.Clamp(Mathf.RoundToInt(PlayerNeeds.alcohol), 0, 100) : (byte)0;
            msg.UnsoldHeldPrefab = unsoldHeldPrefab;
            msg.UnsoldHeldPos = unsoldHeldPos;
            msg.UnsoldHeldRot = unsoldHeldRot;

            CoopBehaviour.Instance?.ProjectAdminBody(msg);
            float unscaledNow = Time.unscaledTime;
            var currentSample = PlayerPoseSample.From(msg);
            bool activeDelta = !_poseSender.HasSent || PlayerPoseSample.IsActiveDelta(
                in _lastSentPose, _lastSentEmote, _lastSentEmoteTick,
                in currentSample, msg.Emote, msg.EmoteTick);
            if (!_poseSender.TrySend(activeDelta, unscaledNow, tick, out msg.PoseSequence, out msg.Tick))
                return;

            currentSample.Tick = msg.Tick;
            currentSample.PoseSequence = msg.PoseSequence;
            _lastSentPose = currentSample;
            _lastSentEmote = msg.Emote;
            _lastSentEmoteTick = msg.EmoteTick;

            if(captureOnly!=null){captureOnly(msg);return;}
            uint previousNative=ded.AdminBodyNativePoseSequence;
            ded.Send(msg, LiteNetLib.DeliveryMethod.Unreliable);
            uint sentSequence=ded.SupportsNativeRescueV2?(ded.AdminBodyNativePoseSequence!=previousNative?ded.AdminBodyNativePoseSequence:0):msg.PoseSequence;
            CoopBehaviour.Instance?.ObserveFreeBodyPose(ded,msg,sentSequence);
        }

        /// <summary>
        /// Скорость собственного хода игрока в плоскости, м/с, ОТНОСИТЕЛЬНО опоры.
        ///
        /// <c>Refs.charController</c> — это <see cref="CharacterController"/> на playerController,
        /// который на борту parent-ится к <c>walkCol</c> (неподвижной копии лодки, по которой игрок
        /// ходит на самом деле), а на берегу — к <c>_shifting world</c>. Обе опоры неподвижны, поэтому
        /// скорость контроллера — это шаг человека, а не ход судна. Unity считает её из последнего
        /// <c>Move()</c>, так что ни смена родителя при посадке, ни сдвиг плавающего начала координат
        /// (он телепортирует трансформы, а не двигает их) в неё не попадают.
        /// </summary>
        private float LocalDeckSpeed(out bool available)
        {
            available = false;
            CharacterController cc;
            try { cc = Refs.charController; }
            catch { return 0f; }
            if (cc == null) return 0f;   // мир ещё не загружен — получатель откатится на вывод из Vel
            available = true;
            // Управление могло быть отобрано (ведомый сон, пауза хоста): двигаться нечем, а
            // velocity у выключенного контроллера читать незачем.
            if (!cc.enabled) return 0f;
            Vector3 v = cc.velocity;
            v.y = 0f;
            return v.magnitude;
        }

        /// <summary>
        /// Скорость рыскания игрока, град/с, тоже относительно опоры: <c>localRotation</c> контроллера
        /// задаётся мышью и меряется в кадре той же неподвижной опоры, поэтому поворот лодки в него не
        /// протекает. Начало координат только переносится, но не вращается, так что углу оно не вредит.
        /// </summary>
        private float LocalTurnRate(double captureTimeMs, bool available)
        {
            if (!available) { _haveYaw = false; return 0f; }
            Transform ctrl;
            try { ctrl = Refs.charController != null ? Refs.charController.transform : null; }
            catch { ctrl = null; }
            if (ctrl == null) { _haveYaw = false; return 0f; }

            float yaw = ctrl.localEulerAngles.y;
            float rate = 0f;
            if (_haveYaw)
            {
                float secs = (float)((captureTimeMs - _lastYawTimeMs) * 0.001);
                if (secs > 0.0001f) rate = Mathf.DeltaAngle(_lastYaw, yaw) / secs;
            }
            _lastYaw = yaw;
            _lastYawTimeMs = captureTimeMs;
            _haveYaw = true;
            return rate;
        }

        private float _lastYaw;
        private double _lastYawTimeMs;
        private bool _haveYaw;

        private readonly LocalHandProbe _handProbe = new LocalHandProbe();
        /// <summary>The local avatar reaches with its free right hand for a point on an object for a while.</summary>
        public void ReachFor(Transform anchor, Vector3 local, float seconds) => _handProbe.Reach(anchor, local, seconds);

        private EmoteId _emote;
        private long _emoteTick;
        private float _localCheersAt = -99f;
        private float _lastCheersClinkAt = -99f;
        private float _localAirborneSince = -1f;

        /// <summary>Debounced grounded check so 1-frame pitching-deck flickers or unmatched step surfaces never kill dances.</summary>
        private bool IsLocalGroundedForEmote(bool sitting, bool lying, byte stepBits)
        {
            if (sitting || lying)
            {
                _localAirborneSince = -1f;
                return true;
            }
            bool ccGrounded = true;
            try
            {
                CharacterController cc = Refs.charController;
                if (cc != null && cc.enabled) ccGrounded = cc.isGrounded;
            }
            catch { }
            bool groundedNow = ccGrounded || StepSignal.Ground(stepBits) != StepGround.None;
            if (groundedNow)
            {
                _localAirborneSince = -1f;
                return true;
            }
            float now = Time.unscaledTime;
            if (_localAirborneSince < 0f) _localAirborneSince = now;
            return (now - _localAirborneSince) < 0.22f;
        }

        /// <summary>Шаг быстрее этого прерывает жест.</summary>
        private const float EmoteCancelSpeed = 0.6f;

        /// <summary>Выкрик звучит, только если жест начался не раньше этого (мс): вошедший посреди
        /// жеста и запоздавший пакет его не повторяют.</summary>
        private const long EmoteVoiceWindowMs = 1500;

        /// <summary>Держать жест, пока вызывается каждый кадр: запускает его, если он не идёт.</summary>
        public void SustainEmote(EmoteId id)
        {
            if (_emote != id) StartEmote(id);
        }

        /// <summary>Снять жест, если идёт именно он.</summary>
        public void StopEmote(EmoteId id)
        {
            if (_emote == id) _emote = EmoteId.None;
        }

        /// <summary>
        /// The remote player the local camera looks at from close by: any part of the body within
        /// <paramref name="maxDistance"/> metres and <paramref name="maxAngleDeg"/> of the view axis.
        /// </summary>
        public bool TryAimedRemote(float maxDistance, float maxAngleDeg, out uint netId)
        {
            netId = 0;
            Camera cam = PickRenderCamera();
            if (cam == null) return false;
            float best = 0f, bestDistance = 0f;
            foreach (var kv in _remotes)
            {
                RemoteAvatar a = kv.Value;
                if (a.Go == null || a.WaitingForFirstPose || !a.Go.activeInHierarchy) continue;
                float angle = AimAngleToRemote(cam, a, out float distance, maxDistance);
                if (distance > maxDistance || angle >= maxAngleDeg ||
                    netId != 0 && !AvatarPoseMath.AimsBetter(angle, distance, best, bestDistance)) continue;
                best = angle;
                bestDistance = distance;
                netId = kv.Key;
            }
            return netId != 0;
        }

        // The avatar root is the network pose, about 0.6 m above the soles, so the drawn body is measured instead.
        // While seated, Body is shifted ~0.7–0.8 m below the deck to plant Hips on the seat, so use Hips/deck height.
        private static float AimAngleToRemote(Camera cam, RemoteAvatar a, out float distance, float reach = float.PositiveInfinity)
        {
            Vector3 eye = cam.transform.position, look = cam.transform.forward;
            Transform root = a.Go.transform;
            bool seated = (a.Hands & PlayerStateMsg.Lying) == 0 && a.Sitting && a.LeanMode == SitGeometry.LeanMode.None;
            Transform hips = seated && a.NpcLoco != null && a.NpcLoco.RigMap != null && a.NpcLoco.RigMap.Hips.Valid
                ? a.NpcLoco.RigMap.Hips.Transform
                : null;
            Vector3 feet = (hips != null ? hips.position
                : !seated && a.Body != null ? a.Body.position
                : root.position + root.up * AvatarVerticalOffset) - eye;
            Vector3 head = (a.Head != null ? a.Head.position : root.position + root.up * 0.75f) - eye;
            return AvatarPoseMath.AimAngleToBody(
                new AvatarPoseMath.Vec3(look.x, look.y, look.z),
                new AvatarPoseMath.Vec3(feet.x, feet.y, feet.z),
                new AvatarPoseMath.Vec3(head.x, head.y, head.z), reach, out distance);
        }

        /// <summary>Distance from the local camera to a remote player's body, or -1 when it is not drawn.</summary>
        public float DistanceToRemote(uint netId)
        {
            Camera cam = PickRenderCamera();
            if (cam == null || !_remotes.TryGetValue(netId, out RemoteAvatar a) ||
                a.Go == null || a.WaitingForFirstPose || !a.Go.activeInHierarchy) return -1f;
            AimAngleToRemote(cam, a, out float distance);
            return distance;
        }

        private static Material _coinMaterial;

        /// <summary>A coin in the right hand while the player holds out money.</summary>
        private static void ShowCoin(RemoteAvatar a, AvatarArmIk ik, bool show)
        {
            if (!show || ik == null || (!ik.RightUsable && !ik.LeftUsable))
            {
                if (a.Coin != null && a.Coin.activeSelf) a.Coin.SetActive(false);
                return;
            }
            if (a.Coin == null)
            {
                a.Coin = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
                a.Coin.name = "CoopOfferCoin";
                Object.DestroyImmediate(a.Coin.GetComponent<Collider>());   // at once: a collider would push things for a frame
                a.Coin.layer = a.Go.layer;
                a.Coin.transform.SetParent(a.Go.transform, false);
                if (_coinMaterial == null)
                    _coinMaterial = new Material(Shader.Find("Sprites/Default")) { color = new Color(0.95f, 0.76f, 0.22f) };
                a.Coin.GetComponent<Renderer>().sharedMaterial = _coinMaterial;
            }
            if (!a.Coin.activeSelf) a.Coin.SetActive(true);
            Transform root = a.Go.transform;
            // The hand bone is the wrist. The coin lies further out, on the palm: along the forearm,
            // by a part of its length, so the offset fits a model of any size. Bone axes and scale
            // differ between models, hence world space.
            bool right = !ik.LeftGesture;
            Transform hand = right ? ik.RightHand : ik.LeftHand;
            Transform lower = right ? ik.RightForearm : ik.LeftForearm;
            if (hand == null) { a.Coin.SetActive(false); return; }
            Vector3 wrist = hand.position;
            Vector3 along = root.forward;
            float forearm = 0.26f;
            if (lower != null)
            {
                Vector3 bone = wrist - lower.position;
                if (bone.sqrMagnitude > 1e-6f)
                {
                    forearm = bone.magnitude;
                    along = bone / forearm;
                }
            }
            a.Coin.transform.position = wrist + along * (forearm * 0.62f) + root.up * (forearm * 0.16f);
            // Face up and tipped towards whoever stands in front, so it reads as a coin and not as a line.
            a.Coin.transform.rotation = Quaternion.LookRotation(along, root.up) * Quaternion.Euler(-35f, 0f, 0f);
            Vector3 s = root.lossyScale;
            a.Coin.transform.localScale = new Vector3(0.06f / Mathf.Max(0.01f, s.x), 0.004f / Mathf.Max(0.01f, s.y), 0.06f / Mathf.Max(0.01f, s.z));
        }

        /// <summary>Запустить жест или танец локального игрока; повторный выбор зацикленного танца/стойки отменяет его.</summary>
        public void StartEmote(EmoteId id)
        {
            if (EmoteCatalog.Duration(id) <= 0f) return;
            if (EmoteCatalog.IsLooping(id) && _emote == id)
            {
                _emote = EmoteId.None;
                return;
            }
            if ((EmoteCatalog.FlagsOf(id) & EmoteFlags.CancelOnPosture) != 0)
            {
                bool sitting = PlayerSit.Instance?.Sitting == true;
                bool crouch = !sitting && IsLocalCrouching();
                bool lying = LocalLyingWorld(out _, out _);
                byte stepBits = StepSounds.SampleLocal();
                if (sitting || crouch)
                {
                    CoopBehaviour.Notice("Stand up first");
                    return;
                }
                if (lying || StepSignal.Swims(stepBits))
                    return;
            }
            _emote = id;
            _emoteTick = _clock.ServerTick;
            if (id == EmoteId.LandHo) EmoteAudio.PlayLandHoLocal();
            else if (id == EmoteId.Clap)
            {
                PlayerActionAudioCatalog.PlayLocalOneShot(PlayerSoundKind.Clap, 1f, 0.45f);
                PlayerActionSoundSync.Instance?.NotifyLocal(PlayerSoundKind.Clap);
            }
            else if (id == EmoteId.Cheers)
            {
                _localCheersAt = Time.unscaledTime;
                TryTriggerCheersClink();
            }
        }

        private void TryTriggerCheersClink()
        {
            if (_localPlayer == null) return;
            float now = Time.unscaledTime;
            if (now - _localCheersAt > 1.6f || now - _lastCheersClinkAt <= 1.0f) return;
            if (!(ItemSync.Instance?.LocalHeldItem is ShipItemBottle)) return;
            foreach (var a in _remotes.Values)
            {
                if (a.Go == null || !a.Go.activeInHierarchy) continue;
                if ((a.Hands & (PlayerStateMsg.HandRight | PlayerStateMsg.HandLeft)) == 0) continue;
                if (now - a.CheersAt > 1.6f) continue;
                if (Vector3.Distance(_localPlayer.position, a.Go.transform.position) <= 2.2f)
                {
                    _localCheersAt = -99f;
                    a.CheersAt = -99f;
                    _lastCheersClinkAt = now;
                    PlayerActionAudioCatalog.PlayLocalOneShot(PlayerSoundKind.CheersClink, UnityEngine.Random.Range(0.96f, 1.04f), 0.7f);
                    PlayerActionSoundSync.Instance?.NotifyLocal(PlayerSoundKind.CheersClink);
                    return;
                }
            }
        }

        /// <summary>
        /// Игрок лежит в койке или сбит с ног: мировые координаты головы и горизонтальное направление к ногам.
        /// </summary>
        private static bool LocalLyingWorld(out Vector3 headWorld, out Vector3 feetWorld)
        {
            headWorld = feetWorld = Vector3.zero;
            Vector3 feet = Vector3.zero;
            // Сбит брошенным предметом: голова и ноги — по упавшему телу (PlayerKnockdown).
            var knockdown = CoopBehaviour.Instance?.Knockdown;
            if (knockdown != null && knockdown.TryLying(out headWorld, out feet))
            {
                feet = Vector3.ProjectOnPlane(feet, Vector3.up);
            }
            else
            {
                Transform bed;
                try { bed = GameState.inBed; }
                catch { return false; }
                if (bed == null) return false;

                Transform spot = bed.childCount > 0 ? bed.GetChild(0) : bed;
                headWorld = spot.position;
                feet = Vector3.ProjectOnPlane(BedCentre(bed) - spot.position, Vector3.up);
                if (feet.magnitude < 0.25f)
                {
                    feet = Vector3.ProjectOnPlane(spot.forward, Vector3.up);
                    // Взгляд в потолок: тогда к ногам смотрит низ камеры.
                    if (feet.magnitude < 0.5f) feet = Vector3.ProjectOnPlane(-spot.up, Vector3.up);
                }
            }
            if (feet.sqrMagnitude < 1e-4f) return false;

            feetWorld = feet.normalized;
            return true;
        }

        /// <summary>
        /// Игрок лежит в койке: где его голова и в какую сторону ноги — в том же кадре, что и Pos
        /// (палуба <paramref name="boat"/> или реальное пространство).
        /// Голова — точка сна койки (первый дочерний объект, туда игра ставит камеру). Ноги — в
        /// сторону середины койки; если точка сна стоит над серединой, берётся её ориентация.
        /// </summary>
        private static bool LocalLying(Transform boat, out Vector3 head, out Vector3 feetDir)
        {
            head = feetDir = Vector3.zero;
            if (!LocalLyingWorld(out Vector3 headWorld, out Vector3 feet)) return false;
            head = boat != null ? boat.InverseTransformPoint(headWorld) : CoordSpace.LocalToReal(headWorld);
            feetDir = boat != null ? Quaternion.Inverse(boat.rotation) * feet : feet;
            return true;
        }

        /// <summary>Середина койки по форме её коллайдера. Игра выключает коллайдер занятой койки,
        /// а у выключенного <c>bounds</c> пуст, поэтому берётся локальная форма.</summary>
        private static Vector3 BedCentre(Transform bed)
        {
            Collider col = bed.GetComponent<Collider>();
            var box = col as BoxCollider;
            if (box != null) return bed.TransformPoint(box.center);
            var capsule = col as CapsuleCollider;
            if (capsule != null) return bed.TransformPoint(capsule.center);
            var mesh = col as MeshCollider;
            if (mesh != null && mesh.sharedMesh != null) return bed.TransformPoint(mesh.sharedMesh.bounds.center);
            return bed.position;
        }

        /// <summary>Дальше этого от игрока точка хвата не шлётся: рука всё равно не дотянется.</summary>
        private const float MaxHandReach = 4f;

        /// <summary>Точка хвата в кадре передаваемой позы игрока (см. PlayerStateMsg).</summary>
        private static bool ToHandLocal(Vector3 world, Vector3 bodyPos, Quaternion bodyRot, out Vector3 local)
        {
            local = Quaternion.Inverse(bodyRot) * (world - bodyPos);
            return local.sqrMagnitude <= MaxHandReach * MaxHandReach;
        }
    }
}
