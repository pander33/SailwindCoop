using System.Collections.Generic;
using System.Reflection;
using SailwindCoop.Avatar;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using SailwindCoop.Voice;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Stage 1 — mutual player presence. Sends this machine's player pose (in real
    /// space) at the snapshot rate, and renders every other player as a smoothed
    /// remote avatar via <see cref="NetTransform"/>. The host relays clients' poses
    /// to other clients so 3+ players already work without a rewrite (F2/F3 spirit).
    /// </summary>
    public sealed partial class PlayerSync
    {
        private sealed class RemoteAvatar
        {
            public GameObject Go;
            public Transform Body;
            public Transform Head;
            public readonly List<PoseSegment> Poses = new List<PoseSegment>();
            public readonly SupportHistory<PlayerPoseSample> History = new SupportHistory<PlayerPoseSample>(m => m.Tick,
                (a, b) => a.Frame == b.Frame && (a.Frame != CoordFrame.Boat || a.BoatIndex == b.BoatIndex));
            public PlayerPoseSample LastRecvSample;
            public bool HasLastRecvSample;
            public PoseSegment RenderedPose;
            public int PoseAppliedFrame = -1;
            public readonly PlayerPlaybackClock Playback = new PlayerPlaybackClock();
            public int PlaybackFrame = -1;
            public double PlaybackTick;
            public Quaternion HeadWorldRot = Quaternion.identity;
            public bool SkeletalHead;
            public float NpcTargetSpeedMps;
            public float NpcTargetForwardMps;
            public float NpcTargetStrafeMps;
            public float NpcTargetVertMps;
            public float AnimTargetTurn;
            public float AnimTargetCrouch;
            public bool AnimMoving;
            public Quaternion LastAnimRot;
            public long LastAnimTick;
            public CoordFrame LastAnimFrame;
            public CoordFrame LastPoseFrame;
            public ushort LastPoseBoatIndex;
            public bool HasPoseFrame;
            public long LastPoseTick;
            public bool WaitingForFirstPose;
            public bool HasAnimSnapshot;
            public float VisualOffsetY;
            public NpcLocomotionDriver NpcLoco;   // procedural gait for NPC-skin avatars (no Animator)
            public bool NpcFitPending;            // one-time feet-on-deck fit awaiting valid bounds
            public int NpcFitReadyFrame;          // earliest frameCount after neutral rig pose has rendered
            public AvatarRigDriver Rig;           // owns the arm IK; null on the primitive fallback
            public string AppliedAvatarSignature; // resolved NPC signature currently rendered (for in-place restyle & collision refresh)
            public byte Hands;                    // PlayerStateMsg.HandRight / HandLeft / Lying / Sitting, StepSignal bits
            public readonly AvatarStepAudio Steps = new AvatarStepAudio();
            public readonly AvatarActionAudio ActionAudio = new AvatarActionAudio();
            public WorldAudioOcclusion.Tracker AudioOcclusion;
            public AudioSource EmoteSource;
            public AudioLowPassFilter EmoteFilter;
            public float StateAt;                 // Time.unscaledTime of the last PlayerState
            public Vector3 LieHead, LieDir;       // last bed pose, in the frame of the player pose (boat or real)
            public Vector3 HandR, HandL;          // grip points in the avatar root's frame
            public GameObject Coin;               // shown in the hand while the player offers money
            public EmoteId Emote;
            public long EmoteTick;                // host-clock start of the current emote
            public long EmoteVoicedTick;          // start tick of the emote whose shout was played
            public long? PendingEmoteVoiceTick;
            public long EmoteSoundTick;
            public bool Sitting;
            public bool SittingLedge;
            public uint NetId;
            public SitGeometry.LeanMode LeanMode;
            public float Drunk;
            public readonly AvatarBodyEffects BodyEffects = new AvatarBodyEffects();
            public readonly AvatarActionOverlays ActionOverlays = new AvatarActionOverlays();
            public VoiceAvatarVisuals.VoiceVisualState VoiceVisual;
            public Vector3 LastSampleVel;
            public float CheersAt = -99f;
            public Vector3 PlacedZeroLocal;
        }

        private sealed class PoseSegment
        {
            public readonly CoordFrame Frame;
            public readonly ushort BoatIndex;
            public long Start { get; private set; }
            public long LastTick;
            public Transform Boat;
            public readonly NetTransform Net = new NetTransform { SmoothUnderruns = true, RecoverStalledPosition = true };
            public readonly SnapshotBuffer<PlayerPoseSample> Details = new SnapshotBuffer<PlayerPoseSample>(m => m.Tick, 32);
            private System.Func<Quaternion, Quaternion> _boatRotConverter;

            public PoseSegment(in PlayerPoseSample first)
            {
                Frame = first.Frame;
                BoatIndex = first.BoatIndex;
                Start = LastTick = first.Tick;
            }

            public bool Matches(in PlayerPoseSample msg) => Frame == msg.Frame && (Frame != CoordFrame.Boat || BoatIndex == msg.BoatIndex);

            public void Push(in PlayerPoseSample msg)
            {
                LastTick = System.Math.Max(LastTick, msg.Tick);
                Net.Push(msg.Tick, msg.Pos, msg.Rot, msg.Vel);
                Details.Push(msg);
            }

            public bool Resolve()
            {
                if (Frame != CoordFrame.Boat) return true;
                var boat = BoatLocator.FindByIndex(BoatIndex);
                if (boat == null) return false;
                if (Boat != boat)
                {
                    Boat = boat;
                    Net.ToWorldPos = boat.TransformPoint;
                    Net.ToWorldRot = _boatRotConverter ?? (_boatRotConverter = q => Boat != null ? Boat.rotation * q : q);
                    Net.ToWorldOffset = boat.TransformVector;
                }
                return true;
            }
        }
        private readonly CoopNet _net;
        private readonly Dictionary<uint, RemoteAvatar> _remotes = new Dictionary<uint, RemoteAvatar>();
        // netId -> NPC appearance wire key the remote player chose (default = npc:auto).
        private readonly Dictionary<uint, string> _remoteAvatarFile = new Dictionary<uint, string>();
        // netId -> next retry time (realtime) for players whose NPC skin could not be built yet
        // (no template captured) and who are temporarily shown with the primitive fallback avatar.
        private readonly Dictionary<uint, float> _npcRetryAt = new Dictionary<uint, float>();
        private const float NpcRetrySec = 5f;
        private struct CachedVoiceOrigin
        {
            public Vector3 RealPos;
            public Vector3 LocalPos;
        }
        private readonly Dictionary<uint, CachedVoiceOrigin> _voiceOrigins = new Dictionary<uint, CachedVoiceOrigin>();
        private CachedVoiceOrigin _cachedEars;
        private bool _hasCachedEars;

        // World-frame converters are frame-independent, so one shared instance each is enough. Assigning
        // a method group / lambda per packet would allocate a delegate every time.

        private Transform _localPlayer;
        private PlayerEmbarkerNew _emb;
        private float _embRetryAt;
        private const float EmbRetrySec = 0.5f;

        /// <summary>Frame of the last <c>FindObjectOfType&lt;PlayerEmbarkerNew&gt;</c> scan — the search is
        /// reached several times per frame and must not repeat within one.</summary>
        private int _embScanFrame = -1;

        /// <summary>When <c>GameState.playing</c> last became true, or -1 outside a world.</summary>
        private float _inWorldSince = -1f;

        /// <summary>How long after a world comes up the embarker search runs every frame before it
        /// falls back to <see cref="EmbRetrySec"/> polling.</summary>
        private const float EmbEagerSec = 5f;

        /// <summary>How long the deck latch survives once the player is neither embarked nor seen
        /// standing on the boat (see <see cref="CurrentBoat"/>).</summary>
        private const float LatchStaleSec = 5f;
        private const float StepStateMaxAge = 0.85f;
        private Transform _lastLocalBoat;
        private ushort _lastLocalBoatIndex = BoatLocator.NoBoat;

        /// <summary><see cref="BoatLocator.SetEpoch"/> as of when <see cref="_lastLocalBoatIndex"/> was
        /// resolved. The cached index is only reusable while the boat set has not moved under it.</summary>
        private int _lastLocalBoatEpoch = -1;
        private float _lastLocalBoatSeenAt;
        private float _boatSurfaceValidUntil;
        private bool _dumped;
        private float _sendTimer;
        private Vector3 _lastRealPos;
        private double _lastCaptureTimeMs;
        private bool _haveLast;
        private CoordFrame _lastFrame;
        private Transform _lastFrameBoat;
        private PlayerCrouching _localCrouching;
        private bool _lastLocalCrouch;
        private float _lastLocalCrouchHeight;
        private readonly PlayerStateMsg _outboundPose = new PlayerStateMsg();
        private PlayerPoseSample _lastSentPose;
        private byte _lastSentEmote;
        private long _lastSentEmoteTick;
        private bool _haveSentPose;
        private float _poseActiveUntil;
        private float _lastPoseSentAt = -999f;

        private struct SenderRelayState
        {
            public bool HasState;
            public CoordFrame Frame;
            public ushort BoatIndex;
            public byte Hands;
            public byte SitFlags;
            public bool Crouch;
            public byte Emote;
            public long EmoteTick;
        }
        private readonly Dictionary<uint, SenderRelayState> _senderRelayState = new Dictionary<uint, SenderRelayState>();
        private readonly Dictionary<ulong, float> _distantPoseSentAt = new Dictionary<ulong, float>();
        private readonly List<ulong> _distantPruneScratch = new List<ulong>();
        private System.Func<uint, bool> _poseRecipientFilter;
        private uint _filterSenderId;
        private bool _filterForceImmediate;
        private bool _filterHasRealPos;
        private CoordFrame _filterSubjectFrame;
        private ushort _filterSubjectBoat;
        private Vector3 _filterSubjectRealPos;
        private float _filterNow;
        private static readonly RaycastHit[] _surfaceHits = new RaycastHit[128];
        private static readonly HarmonyLib.AccessTools.FieldRef<PlayerCrouching, bool> RefCrouching = InitCrouchingRef();
        private static readonly FieldInfo CrouchingField =
            typeof(PlayerCrouching).GetField("crouching", BindingFlags.Instance | BindingFlags.NonPublic);

        private static HarmonyLib.AccessTools.FieldRef<PlayerCrouching, bool> InitCrouchingRef()
        {
            try { return HarmonyLib.AccessTools.FieldRefAccess<PlayerCrouching, bool>("crouching"); }
            catch { return null; }
        }

        public float InterpDelayMs = 100f;
        public int SnapshotHz = 20;

        public int RemoteCount => _remotes.Count;

        /// <summary>The model of a remote player, or null while it has none (not created yet, gone).</summary>
        internal GameObject RemoteAvatarObject(uint netId)
            => _remotes.TryGetValue(netId, out RemoteAvatar a) && a.Go != null ? a.Go : null;
        internal Transform RemoteAvatarBody(uint netId)
            => _remotes.TryGetValue(netId, out RemoteAvatar a)
                ? (a.Body != null ? a.Body : (a.Go != null ? a.Go.transform : null))
                : null;
        public bool LocalPlayerFound => _localPlayer != null;
        public int LocalBoatIndex
        {
            get
            {
                Transform boat = CurrentBoat();
                return boat == null ? BoatLocator.NoBoat : ResolveBoatIndex(boat);
            }
        }

        public int GetLastBoatIndex(uint netId)
        {
            if (netId == _net.MyNetId) return LocalBoatIndex;
            if (!_remotes.TryGetValue(netId, out RemoteAvatar avatar) || !avatar.HasPoseFrame)
                return BoatLocator.NoBoat;
            return avatar.LastPoseFrame == CoordFrame.Boat
                ? avatar.LastPoseBoatIndex
                : BoatLocator.NoBoat;
        }

        /// <summary>Whatever we currently track as the local player — normally
        /// <c>PlayerEmbarkerNew.playerObserver</c>, but possibly the main camera fallback (see
        /// <see cref="EnsureLocalPlayer"/>). Fine for distance/diagnostic reads; do NOT write to it.</summary>
        public Transform LocalPlayer => _localPlayer;

        /// <summary>
        /// The real player body (<c>PlayerEmbarkerNew.playerObserver</c>), or null while it does not
        /// exist yet. Unlike <see cref="LocalPlayer"/> this never degrades to the camera transform, so
        /// it is the only thing safe to REPOSITION — <see cref="BoatSync"/> uses it to keep us on the
        /// deck across a boat correction, and writing to the camera there would detach the view from
        /// the body. Resolved live rather than cached because the camera fallback, once taken, sticks
        /// for the rest of the session.
        /// </summary>
        public Transform LocalPlayerBody => _emb != null ? _emb.playerObserver : null;

        /// <summary>
        /// <see cref="LocalPlayerBody"/>, resolving the embarker right now if it has not been found yet.
        ///
        /// The plain property is a pure read of <c>_emb</c>, which <see cref="Tick"/> populates — and Tick
        /// is step 19 of the frame pipeline while <c>BoatSync.ApplyRemote</c> is step 3. On a fresh join
        /// the boat engages before Tick has ever run, so a caller there sees a null body on exactly the
        /// frame that matters and its carry silently no-ops. Same reason and same shape as
        /// <see cref="ResolveLocalBoatNow"/>; <see cref="EnsureLocalPlayer"/> scans at most once per frame,
        /// so calling both costs one scan, not two.
        /// </summary>
        public Transform ResolveLocalPlayerBodyNow()
        {
            EnsureLocalPlayer();
            return LocalPlayerBody;
        }

        /// <summary>
        /// The deck the local player is believed to be on, or null when ashore/unknown. While the game
        /// has the player embarked it is that hull, whatever is under the feet. For a player who is
        /// not embarked it is set on a positive standing-surface probe and cleared only on a positive
        /// NON-boat one, so it survives inconclusive frames (mid-jump) while still going null the
        /// moment the player is seen standing on something that isn't the ship.
        /// </summary>
        public Transform LocalBoat => _lastLocalBoat;

        internal bool TryGetNearestCrewFeet(Transform frame, Vector3 near, float shoreRadius, Transform boat, out Vector3 feet)
        {
            feet = Vector3.zero;
            float best = float.PositiveInfinity;
            ushort boatIndex = BoatLocator.IndexOf(boat);
            foreach (var avatar in _remotes.Values)
            {
                var pose = avatar.RenderedPose;
                if (avatar.Go == null || pose == null || avatar.WaitingForFirstPose) continue;
                if (boat != null ? pose.Frame != CoordFrame.Boat || pose.BoatIndex != boatIndex : pose.Frame == CoordFrame.Boat)
                    continue;
                Vector3 position = avatar.Go.transform.position;
                if (boat == null)
                {
                    Vector3 local = frame.InverseTransformPoint(position);
                    if (local.x * local.x + local.z * local.z > shoreRadius * shoreRadius) continue;
                }
                float distance = (position - near).sqrMagnitude;
                if (distance >= best) continue;
                best = distance;
                feet = position;
            }
            return best < float.PositiveInfinity;
        }

        /// <summary>Where another player stands on this deck, in the hull's own space.</summary>
        public bool TryGetCrewDeckPos(Transform boat, out Vector3 localPos)
        {
            localPos = Vector3.zero;
            ushort index = BoatLocator.IndexOf(boat);
            if (index == BoatLocator.NoBoat) return false;
            foreach (var a in _remotes.Values)
            {
                var pose = a.RenderedPose;
                if (a.Go == null || pose == null || pose.Frame != CoordFrame.Boat || pose.BoatIndex != index ||
                    a.WaitingForFirstPose || pose.Boat != boat) continue;
                localPos = boat.InverseTransformPoint(a.Go.transform.position);
                return true;
            }
            return false;
        }
        public string LocalCrouchText => "local " + (_lastLocalCrouch ? "YES" : "—") +
                                         ", h " + _lastLocalCrouchHeight.ToString("0.00");
        public string NearestRemoteAnim
        {
            get
            {
                RemoteAvatar best = null;
                float bestDist = -1f;
                foreach (var a in _remotes.Values)
                {
                    if (a.Go == null) continue;
                    float d = _localPlayer != null ? Vector3.Distance(_localPlayer.position, a.Go.transform.position) : 0f;
                    if (best == null || d < bestDist)
                    {
                        best = a;
                        bestDist = d;
                    }
                }
                if (best == null) return "—";
                if (best.NpcLoco != null)
                    return "NPC " + (best.NpcLoco.Ready ? "ready" : "missing leg bones") +
                           ", Speed " + best.NpcTargetSpeedMps.ToString("0.00") + " m/s" +
                           ", Turn " + best.AnimTargetTurn.ToString("0.00") +
                           ", Crouch " + best.AnimTargetCrouch.ToString("0.0") +
                           ", Look " + best.NpcLoco.TargetPitch.ToString("0.0") + "/" +
                           best.NpcLoco.TargetYaw.ToString("0.0") + HandsText(best);
                return "primitive fallback";
            }
        }

        private static string HandsText(RemoteAvatar a)
        {
            AvatarArmIk ik = a.Rig != null ? a.Rig.Ik : null;
            return ", Hands " + (ik == null
                ? "no IK"
                : ik.RightWeight.ToString("0.0") + "/" + ik.LeftWeight.ToString("0.0"));
        }

        /// <summary>Distance from the local player to the nearest remote avatar, or -1 if none.</summary>
        public float NearestRemoteDistance
        {
            get
            {
                if (_localPlayer == null) return -1f;
                float best = -1f;
                foreach (var a in _remotes.Values)
                {
                    if (a.Go == null) continue;
                    float d = Vector3.Distance(_localPlayer.position, a.Go.transform.position);
                    if (best < 0f || d < best) best = d;
                }
                return best;
            }
        }

        /// <summary>
        /// Мировые позиции отрисованных сейчас удалённых игроков, дописываются в переданный список.
        ///
        /// Список принимается извне, а не возвращается: единственный потребитель —
        /// <see cref="NpcBoatPatches"/>, который зовёт это из <c>BoatHorizon.DistanceCheck</c>, то есть
        /// потенциально по разу на каждый корабль каждый кадр. Возвращать новый список означало бы
        /// мусор в куче на горячем пути.
        /// </summary>
        public void CollectRemotePositions(List<Vector3> into)
        {
            if (into == null) return;
            foreach (var a in _remotes.Values)
            {
                if (a.Go == null) continue;
                into.Add(a.Go.transform.position);
            }
        }

        public void CollectOccupiedBoats(HashSet<ushort> into)
        {
            if (into == null) return;
            int localBoat = LocalBoatIndex;
            if (localBoat >= 0 && localBoat != BoatLocator.NoBoat)
                into.Add((ushort)localBoat);
            foreach (var a in _remotes.Values)
            {
                if (a.HasPoseFrame && a.LastPoseFrame == CoordFrame.Boat && a.LastPoseBoatIndex != BoatLocator.NoBoat)
                    into.Add(a.LastPoseBoatIndex);
            }
        }

        internal bool AnyRemoteOnBoat(ushort boatId)
        {
            if (boatId == BoatLocator.NoBoat) return false;
            foreach (var a in _remotes.Values)
            {
                if (a.HasPoseFrame && a.LastPoseFrame == CoordFrame.Boat && a.LastPoseBoatIndex == boatId)
                    return true;
            }
            return false;
        }

        private static Vector3 GetAvatarShiftedHeadLocal(RemoteAvatar a)
        {
            Vector3 rawLocal = a.Head != null
                ? a.Head.position
                : (a.Go.transform.position + a.Go.transform.up * 0.75f);
            Vector3 shiftDelta = CoordSpace.RealToLocal(Vector3.zero) - a.PlacedZeroLocal;
            return rawLocal + shiftDelta;
        }

        private float LocalHeadOffset()
        {
            if (_localCrouching != null)
            {
                try
                {
                    float h = _localCrouching.GetCurrentHeadHeight();
                    if (h > 0.05f && h < 1.5f) return h;
                }
                catch { }
            }
            return 0.75f;
        }

        public bool TryGetRemoteVoiceOrigin(uint netId, out Vector3 worldPos)
        {
            if (_remotes.TryGetValue(netId, out RemoteAvatar a) && a.Go != null && !a.WaitingForFirstPose)
            {
                worldPos = GetAvatarShiftedHeadLocal(a);
                return true;
            }
            if (_voiceOrigins.TryGetValue(netId, out CachedVoiceOrigin cached))
            {
                worldPos = CoordSpace.RealToLocal(cached.RealPos);
                return true;
            }
            worldPos = Vector3.zero;
            return false;
        }

        public bool TryGetRemoteVoiceRealPos(uint netId, out Vector3 realPos)
        {
            if (_remotes.TryGetValue(netId, out RemoteAvatar a) && a.Go != null && !a.WaitingForFirstPose)
            {
                realPos = CoordSpace.LocalToReal(GetAvatarShiftedHeadLocal(a));
                return true;
            }
            if (_voiceOrigins.TryGetValue(netId, out CachedVoiceOrigin cached))
            {
                realPos = cached.RealPos;
                return true;
            }
            realPos = Vector3.zero;
            return false;
        }

        public bool TryGetLocalSpeakerOrigin(out Vector3 worldPos)
        {
            if (!BoatCamera.on && !FreeCamCompat.IsFreeCameraOn && !FreeCamCompat.IsPhotoModeOpen)
            {
                Camera cam = PickRenderCamera();
                if (cam != null)
                {
                    worldPos = cam.transform.position;
                    return true;
                }
            }
            try
            {
                if (GameState.inBed != null)
                {
                    Transform headSpot = GameState.inBed.childCount > 0 ? GameState.inBed.GetChild(0) : GameState.inBed.transform;
                    if (headSpot != null)
                    {
                        worldPos = headSpot.position;
                        return true;
                    }
                }
            }
            catch { }
            Transform body = ResolveLocalPlayerBodyNow() ?? _localPlayer;
            if (body != null)
            {
                bool isRealBody = LocalPlayerBody != null && body == LocalPlayerBody;
                worldPos = isRealBody ? (body.position + body.up * LocalHeadOffset()) : body.position;
                return true;
            }
            worldPos = Vector3.zero;
            return false;
        }

        public bool TryGetLocalSpeakerRealPos(out Vector3 realPos)
        {
            if (TryGetLocalSpeakerOrigin(out Vector3 localPos))
            {
                realPos = CoordSpace.LocalToReal(localPos);
                return true;
            }
            realPos = Vector3.zero;
            return false;
        }

        public bool TryGetLocalListenerOrigin(out Vector3 worldPos)
        {
            AudioListener ears = PickAudioListener();
            if (ears != null)
            {
                worldPos = ears.transform.position;
                Vector3 real = CoordSpace.LocalToReal(worldPos);
                _cachedEars = new CachedVoiceOrigin { LocalPos = worldPos, RealPos = real };
                _hasCachedEars = true;
                return true;
            }
            Camera cam = PickRenderCamera();
            if (cam != null)
            {
                worldPos = cam.transform.position;
                Vector3 real = CoordSpace.LocalToReal(worldPos);
                _cachedEars = new CachedVoiceOrigin { LocalPos = worldPos, RealPos = real };
                _hasCachedEars = true;
                return true;
            }
            Transform body = ResolveLocalPlayerBodyNow() ?? _localPlayer;
            if (body != null)
            {
                bool isRealBody = LocalPlayerBody != null && body == LocalPlayerBody;
                worldPos = isRealBody ? (body.position + body.up * LocalHeadOffset()) : body.position;
                Vector3 real = CoordSpace.LocalToReal(worldPos);
                _cachedEars = new CachedVoiceOrigin { LocalPos = worldPos, RealPos = real };
                _hasCachedEars = true;
                return true;
            }
            if (_hasCachedEars)
            {
                worldPos = CoordSpace.RealToLocal(_cachedEars.RealPos);
                return true;
            }
            worldPos = Vector3.zero;
            return false;
        }

        public bool TryGetLocalListenerRealPos(out Vector3 realPos)
        {
            if (TryGetLocalListenerOrigin(out Vector3 localPos))
            {
                realPos = CoordSpace.LocalToReal(localPos);
                return true;
            }
            if (_hasCachedEars)
            {
                realPos = _cachedEars.RealPos;
                return true;
            }
            realPos = Vector3.zero;
            return false;
        }

        public PlayerSync(CoopNet net)
        {
            _net = net;
            _poseRecipientFilter = ShouldRelayPoseToRecipient;
        }

        // -----------------------------------------------------------------
        // Outbound: send my pose
        // -----------------------------------------------------------------

        internal void SendLocalPose(float unscaledDt)
        {
            if (_net.State != LinkState.Connected) return;
            if (GameState.currentlyLoading)
            {
                _haveLast = false;
                return;
            }
            if (!CoordSpace.Ready) return;

            EnsureLocalPlayer();
            if (_localPlayer == null) return;

            float interval = 1f / Mathf.Max(1, SnapshotHz);
            _sendTimer += unscaledDt;
            if (_sendTimer < interval) return;
            _sendTimer %= interval;

            double captureTimeMs = _net.Clock.LocalTimeMs;
            long tick = (long)System.Math.Round(captureTimeMs + _net.Clock.OffsetMs);
            Transform pl = _localPlayer;
            Transform boat = CurrentBoat();
            ushort boatIndex = BoatLocator.NoBoat;
            if (boat != null)
            {
                boatIndex = ResolveBoatIndex(boat);
                if (boatIndex == BoatLocator.NoBoat)
                    boat = null;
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
            try { detachedCam = BoatCamera.on || FreeCamCompat.IsFreeCameraOn || FreeCamCompat.IsPhotoModeOpen; }
            catch { }
            Camera renderCamera = detachedCam ? null : PickRenderCamera();
            Quaternion bodyWorldRot = sitting && PlayerSit.Instance.TryGetBodyWorldRotation(boat, out Quaternion sitWorldRot)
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
                // Первые доли секунды шаг не считаем: иначе жест сбивала бы инерция остановки.
                if (emoteSecs >= EmoteCatalog.Duration(_emote) ||
                    (_emote != EmoteId.Offer && emoteSecs > 0.3f && moveSpeed > EmoteCancelSpeed))
                    _emote = EmoteId.None;
            }

            var msg = _outboundPose;
            msg.NetId = _net.MyNetId;
            msg.Tick = tick;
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

            float unscaledNow = Time.unscaledTime;
            var currentSample = PlayerPoseSample.From(msg);
            bool activeDelta = !_haveSentPose || PlayerPoseSample.IsActiveDelta(
                in _lastSentPose, _lastSentEmote, _lastSentEmoteTick,
                in currentSample, msg.Emote, msg.EmoteTick);
            if (!PlayerStreamPolicy.ShouldSendLocal(_haveSentPose, activeDelta, unscaledNow, _lastPoseSentAt, ref _poseActiveUntil))
                return;

            _lastSentPose = currentSample;
            _lastSentEmote = msg.Emote;
            _lastSentEmoteTick = msg.EmoteTick;
            _haveSentPose = true;
            _lastPoseSentAt = unscaledNow;

            if (_net.Role == Role.Host)
                SendPoseToClients(msg, excludePeer: null);
            else
                _net.Broadcast(msg, LiteNetLib.DeliveryMethod.Unreliable);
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
        /// The remote player the local camera looks at from close by: within
        /// <paramref name="maxDistance"/> metres and <paramref name="maxAngleDeg"/> of the view axis.
        /// </summary>
        public bool TryAimedRemote(float maxDistance, float maxAngleDeg, out uint netId)
        {
            netId = 0;
            Camera cam = PickRenderCamera();
            if (cam == null) return false;
            Vector3 eye = cam.transform.position, look = cam.transform.forward;
            float best = maxAngleDeg;
            foreach (var kv in _remotes)
            {
                RemoteAvatar a = kv.Value;
                if (a.Go == null) continue;
                // Chest height: the root of an avatar is at its feet.
                Vector3 to = a.Go.transform.position + a.Go.transform.up * 1.2f - eye;
                if (to.magnitude > maxDistance) continue;
                float angle = Vector3.Angle(look, to);
                if (angle >= best) continue;
                best = angle;
                netId = kv.Key;
            }
            return netId != 0;
        }

        /// <summary>Distance from the local camera to a remote player's chest, or -1 when it is not drawn.</summary>
        public float DistanceToRemote(uint netId)
        {
            Camera cam = PickRenderCamera();
            if (cam == null || !_remotes.TryGetValue(netId, out RemoteAvatar a) || a.Go == null) return -1f;
            return Vector3.Distance(cam.transform.position, a.Go.transform.position + a.Go.transform.up * 1.2f);
        }

        private static Material _coinMaterial;

        /// <summary>A coin in the right hand while the player holds out money.</summary>
        private static void ShowCoin(RemoteAvatar a, AvatarArmIk ik, bool show)
        {
            if (!show || ik == null || ik.RightHand == null)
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
            Vector3 wrist = ik.RightHand.position;
            Vector3 along = root.forward;
            float forearm = 0.26f;
            if (ik.RightForearm != null)
            {
                Vector3 bone = wrist - ik.RightForearm.position;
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

        /// <summary>Запустить жест локального игрока; новый жест заменяет идущий.</summary>
        public void StartEmote(EmoteId id)
        {
            if (EmoteCatalog.Duration(id) <= 0f) return;
            _emote = id;
            _emoteTick = _net.Clock.ServerTick;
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

        // -----------------------------------------------------------------
        // Inbound: a player pose arrived
        // -----------------------------------------------------------------

        private static bool TryGetPoseRealPos(CoordFrame frame, ushort boatIndex, Vector3 pos, out Vector3 realPos)
        {
            realPos = Vector3.zero;
            if (!CoordSpace.Ready) return false;
            if (frame == CoordFrame.Boat)
            {
                Transform boat = BoatLocator.FindByIndex(boatIndex);
                if (boat == null) return false;
                realPos = CoordSpace.LocalToReal(boat.TransformPoint(pos));
                return true;
            }
            realPos = pos;
            return true;
        }

        private void SendPoseToClients(PlayerStateMsg msg, LiteNetLib.NetPeer excludePeer)
        {
            float unscaledNow = Time.unscaledTime;
            uint senderId = msg.NetId;
            _senderRelayState.TryGetValue(senderId, out var prev);
            bool forceImmediate = !prev.HasState ||
                prev.Frame != msg.Frame ||
                (msg.Frame == CoordFrame.Boat && prev.BoatIndex != msg.BoatIndex) ||
                prev.Emote != msg.Emote ||
                prev.EmoteTick != msg.EmoteTick ||
                prev.Hands != msg.Hands ||
                prev.SitFlags != msg.SitFlags ||
                prev.Crouch != msg.Crouch;
            _senderRelayState[senderId] = new SenderRelayState
            {
                HasState = true,
                Frame = msg.Frame,
                BoatIndex = msg.BoatIndex,
                Hands = msg.Hands,
                SitFlags = msg.SitFlags,
                Crouch = msg.Crouch,
                Emote = msg.Emote,
                EmoteTick = msg.EmoteTick,
            };

            _filterSenderId = senderId;
            _filterForceImmediate = forceImmediate;
            _filterSubjectFrame = msg.Frame;
            _filterSubjectBoat = msg.BoatIndex;
            _filterNow = unscaledNow;
            _filterHasRealPos = TryGetPoseRealPos(msg.Frame, msg.BoatIndex, msg.Pos, out _filterSubjectRealPos);
            _net.SendUnreliableFiltered(msg, excludePeer, _poseRecipientFilter);
        }

        private bool ShouldRelayPoseToRecipient(uint recipientNetId)
        {
            ulong pairKey = ((ulong)_filterSenderId << 32) | recipientNetId;
            if (_filterForceImmediate || !_filterHasRealPos ||
                !_remotes.TryGetValue(recipientNetId, out var rec) || !rec.HasPoseFrame)
            {
                _distantPoseSentAt[pairKey] = _filterNow;
                return true;
            }

            bool sameBoat = _filterSubjectFrame == CoordFrame.Boat &&
                            rec.LastPoseFrame == CoordFrame.Boat &&
                            _filterSubjectBoat == rec.LastPoseBoatIndex;
            float distSq = 0f;
            if (!sameBoat)
            {
                if (!rec.HasLastRecvSample ||
                    !TryGetPoseRealPos(rec.LastRecvSample.Frame, rec.LastRecvSample.BoatIndex, rec.LastRecvSample.Pos, out Vector3 recReal))
                {
                    _distantPoseSentAt[pairKey] = _filterNow;
                    return true;
                }
                distSq = (recReal - _filterSubjectRealPos).sqrMagnitude;
            }

            float elapsed = _distantPoseSentAt.TryGetValue(pairKey, out float lastSent)
                ? (_filterNow - lastSent)
                : PlayerStreamPolicy.DistantRelayIntervalSec;
            if (!PlayerStreamPolicy.ShouldRelayToPeer(_filterForceImmediate, sameBoat, distSq, elapsed))
                return false;

            _distantPoseSentAt[pairKey] = _filterNow;
            return true;
        }

        public void OnPlayerState(PlayerStateMsg msg, LiteNetLib.NetPeer fromPeer)
        {
            // Host relays a client's pose to the other clients (skip the sender).
            if (_net.Role == Role.Host)
            {
                if (_net.PlayerNetIdForPeer(fromPeer) != msg.NetId) return;
                SendPoseToClients(msg, fromPeer);
            }

            // Never render ourselves.
            if (msg.NetId == _net.MyNetId) return;
            // A pose relayed just before the player left may arrive after the roster that dropped them.
            if (_gone.Contains(msg.NetId)) return;

            var sample = PlayerPoseSample.From(msg);
            if (!_remotes.TryGetValue(msg.NetId, out var a))
            {
                a = CreateAvatar(msg.NetId);
                a.WaitingForFirstPose = true;
                if (a.Go != null) a.Go.SetActive(false);
                _remotes[msg.NetId] = a;
            }
            if (a.HasPoseFrame && sample.Tick <= a.LastPoseTick)
            {
                if (sample.Tick < a.LastPoseTick) InsertReorderedPose(a, in sample);
                return;
            }
            if (_net.Role == Role.Host)
            {
                BoatAuthority.Instance?.Record(msg, fromPeer);
                _net.SetMemberBoat(msg.NetId, msg.Frame == CoordFrame.Boat ? msg.BoatIndex : BoatLocator.NoBoat);
            }
            double localNow = _net.Clock.LocalTimeMs;
            double serverNow = localNow + _net.Clock.OffsetMs;
            bool stationaryKeepalive = a.HasLastRecvSample &&
                PlayerPoseSample.IsStationaryKeepalive(in a.LastRecvSample, (byte)a.Emote, in sample, msg.Emote);
            if (stationaryKeepalive)
                a.Playback.ObserveIdle(sample.Tick, serverNow, localNow);
            else
                a.Playback.Observe(sample.Tick, serverNow, localNow);
            if (!a.History.Push(sample)) return;
            a.LastRecvSample = sample;
            a.HasLastRecvSample = true;
            if (a.History.Restarted) a.Poses.Clear();
            if (a.Poses.Count == 0 || !a.Poses[a.Poses.Count - 1].Matches(in sample))
            {
                a.Poses.Add(new PoseSegment(in sample));
                if (a.Poses.Count > 32) a.Poses.RemoveAt(0);
            }
            a.LastPoseTick = sample.Tick;
            a.LastPoseFrame = sample.Frame;
            a.LastPoseBoatIndex = sample.BoatIndex;
            a.HasPoseFrame = true;

            a.Poses[a.Poses.Count - 1].Push(in sample);
            a.StateAt = Time.unscaledTime;

            if (a.WaitingForFirstPose && CoordSpace.Ready && GameState.playing && !GameState.currentlyLoading)
            {
                bool hasSeed = false;
                Vector3 seedReal = Vector3.zero;
                if (sample.Frame == CoordFrame.World)
                {
                    seedReal = sample.Pos;
                    hasSeed = true;
                }
                else if (sample.Frame == CoordFrame.Boat)
                {
                    Transform boat = BoatLocator.FindByIndex(sample.BoatIndex);
                    if (boat != null)
                    {
                        seedReal = CoordSpace.LocalToReal(boat.TransformPoint(sample.Pos));
                        hasSeed = true;
                    }
                }
                if (hasSeed)
                {
                    seedReal += Vector3.up * 0.75f;
                    _voiceOrigins[msg.NetId] = new CachedVoiceOrigin
                    {
                        LocalPos = CoordSpace.RealToLocal(seedReal),
                        RealPos = seedReal,
                    };
                }
            }

            var emote = (EmoteId)msg.Emote;
            if (emote == EmoteId.LandHo && msg.EmoteTick != a.EmoteVoicedTick)
                a.PendingEmoteVoiceTick = msg.EmoteTick;
            if (emote == EmoteId.Cheers && msg.EmoteTick != a.EmoteSoundTick)
            {
                a.CheersAt = Time.unscaledTime;
                a.EmoteSoundTick = msg.EmoteTick;
                TryTriggerCheersClink();
            }
            a.Emote = emote;
            a.EmoteTick = msg.EmoteTick;
        }

        private static void InsertReorderedPose(RemoteAvatar avatar, in PlayerPoseSample sample)
        {
            if (!avatar.History.Push(sample)) return;
            for (int i = avatar.Poses.Count - 1; i >= 0; i--)
            {
                var existing = avatar.Poses[i];
                if (sample.Tick < existing.Start) continue;
                if (existing.Matches(in sample) && sample.Tick >= existing.Net.OldestTick) { existing.Push(in sample); return; }
                break;
            }
            var old = avatar.Poses.ToArray();
            avatar.Poses.Clear();
            for (int start = 0; start < avatar.History.Count;)
            {
                int end = avatar.History.EndOfRun(start);
                var first = avatar.History[start]; var last = avatar.History[end];
                PoseSegment segment = null;
                foreach (var previous in old)
                    if (previous.Start == first.Tick && previous.LastTick == last.Tick && previous.Matches(in first) &&
                        (sample.Tick < first.Tick || sample.Tick > last.Tick)) { segment = previous; break; }
                if (segment == null)
                {
                    segment = new PoseSegment(in first);
                    for (int i = start; i <= end; i++)
                    {
                        var historySample = avatar.History[i];
                        segment.Push(in historySample);
                    }
                }
                avatar.Poses.Add(segment);
                start = end + 1;
            }
        }

        // -----------------------------------------------------------------
        // Per-frame: drive remote avatars from their buffers
        // -----------------------------------------------------------------

        public void ApplyRemotes()
        {
            if (!CoordSpace.Ready) return;
            double localNow = _net.Clock.LocalTimeMs;
            double now = localNow + _net.Clock.OffsetMs;
            foreach (var a in _remotes.Values)
            {
                if (a.Go == null || a.Poses.Count == 0) continue;
                double renderTick = RenderTick(a, localNow, now);
                int index = 0;
                while (index + 1 < a.Poses.Count && a.Poses[index + 1].Start <= renderTick) index++;
                var pose = a.Poses[index];
                if (!pose.Resolve()) continue;
                if (index != 0) a.Poses.RemoveRange(0, index);
                var previous = a.RenderedPose;
                if (previous == null || previous.Frame != pose.Frame ||
                    (pose.Frame == CoordFrame.Boat && previous.BoatIndex != pose.BoatIndex)) a.HasAnimSnapshot = false;
                if (previous != null && previous != pose && previous.Resolve())
                    pose.Net.ContinueStalledRecovery(previous.Net, pose.Boat, renderTick);
                a.RenderedPose = pose;
                a.History.Prune((long)System.Math.Floor(renderTick));
                ApplyPoseDetails(a, pose, renderTick);
                // The two positions are in different supports. Bridge only nearby samples,
                // after projecting both through the decks already placed this frame.
                var next = a.Poses.Count > 1 ? a.Poses[1] : null;
                if (next == null || renderTick <= pose.LastTick || !next.Resolve() ||
                    !pose.Net.TryApplyTransition(a.Go.transform, next.Net, pose.LastTick, next.Start, renderTick))
                    pose.Net.ApplyAt(a.Go.transform, renderTick);
                a.PoseAppliedFrame = Time.frameCount;
                a.PlacedZeroLocal = CoordSpace.RealToLocal(Vector3.zero);
                if (a.WaitingForFirstPose)
                {
                    a.WaitingForFirstPose = false;
                    a.Go.SetActive(true);
                    if (a.NpcFitPending)
                        a.NpcFitReadyFrame = Mathf.Max(a.NpcFitReadyFrame, Time.frameCount + 1);
                }
                if (a.Go.activeInHierarchy && a.PendingEmoteVoiceTick is long voiceTick)
                {
                    a.PendingEmoteVoiceTick = null;
                    if (now - voiceTick < EmoteVoiceWindowMs)
                    {
                        Vector3 shoutPos = GetAvatarShiftedHeadLocal(a);
                        float shoutOcc = a.AudioOcclusion.EnsureFreshForImmediatePlay(a.NetId, shoutPos, a.RenderedPose?.Boat, 150f);
                        EmoteAudio.PlayLandHoAt(a.Go.transform, ref a.EmoteSource, ref a.EmoteFilter, shoutOcc);
                        a.EmoteVoicedTick = voiceTick;
                    }
                }
                ApplyAvatarPolish(a);
            }
            RetryPendingNpcSkins();
        }

        internal bool TryGetRenderTick(uint netId, double localNow, double serverNow, out double tick)
            => TryGetCarriedPlayback(netId, localNow, serverNow, out tick, out _);

        private double RenderTick(RemoteAvatar avatar, double localNow, double serverNow)
        {
            int frame = Time.frameCount;
            if (avatar.PlaybackFrame != frame)
            {
                avatar.PlaybackTick = avatar.Playback.AdvanceExact(serverNow, localNow, InterpDelayMs);
                avatar.PlaybackFrame = frame;
            }
            return avatar.PlaybackTick;
        }

        private bool TryGetCarriedPlayback(uint holder, double localNow, double serverNow, out double tick, out NetTransform carrier)
        {
            tick = 0;
            carrier = null;
            if (!_remotes.TryGetValue(holder, out var avatar) || !avatar.HasPoseFrame || avatar.Go == null)
                return false;
            tick = RenderTick(avatar, localNow, serverNow);
            if (avatar.PoseAppliedFrame == Time.frameCount) carrier = avatar.RenderedPose.Net;
            return true;
        }

        internal static void ApplyCarriedPose(NetTransform pose, Transform target, uint holder, double localNow, double serverNow,
                                              bool followCarrierPosition = true)
        {
            var players = CoopBehaviour.Instance?.Players;
            if (holder != 0 && players != null &&
                players.TryGetCarriedPlayback(holder, localNow, serverNow, out double tick, out var carrier))
                pose.ApplyAt(target, tick, followCarrierPosition ? carrier : null);
            else
                pose.Apply(target, serverNow);
        }

        internal static void ApplyCarriedPose(SupportPoseBuffer pose, Transform target, uint holder, double localNow, double serverNow)
        {
            var players = CoopBehaviour.Instance?.Players;
            if (holder != 0 && players != null &&
                players.TryGetCarriedPlayback(holder, localNow, serverNow, out double tick, out var carrier))
                pose.ApplyAt(target, tick, carrier);
            else pose.Apply(target, serverNow);
        }

        private void ApplyPoseDetails(RemoteAvatar avatar, PoseSegment pose, double tick)
        {
            var snapshots = pose.Details;
            if (snapshots.Count == 0) return;
            var from = snapshots[0];
            var to = from;
            for (int i = 1; i < snapshots.Count && tick > from.Tick; i++)
            {
                to = snapshots[i];
                if (tick < to.Tick) break;
                from = to;
            }
            bool sameSample = from.Tick == to.Tick;
            float fraction = sameSample ? 0f : Mathf.Clamp01((float)((tick - from.Tick) / (to.Tick - from.Tick)));
            if (!avatar.HasAnimSnapshot || from.Tick > avatar.LastAnimTick)
                UpdateAnimatorTargets(avatar, in from);
            bool hasAnim = sameSample ? from.HasLocalAnim : (from.HasLocalAnim && to.HasLocalAnim);
            if (!sameSample && hasAnim)
            {
                float blendedSpeed = Mathf.Lerp(from.MoveSpeed, to.MoveSpeed, fraction);
                float blendedTurn = Mathf.Lerp(from.TurnRate, to.TurnRate, fraction);
                if (avatar.AnimMoving)
                {
                    if (blendedSpeed < 0.08f) avatar.AnimMoving = false;
                }
                else if (blendedSpeed > 0.18f)
                {
                    avatar.AnimMoving = true;
                }
                avatar.NpcTargetSpeedMps = avatar.AnimMoving ? Mathf.Clamp(blendedSpeed, 0f, 6f) : 0f;
                avatar.AnimTargetTurn = Mathf.Abs(blendedTurn) < 15f ? 0f : Mathf.Clamp(blendedTurn / 180f, -1f, 1f);
            }
            Quaternion interpRot = Quaternion.Slerp(from.Rot, to.Rot, fraction);
            Vector3 interpVel = Vector3.Lerp(from.Vel, to.Vel, fraction);
            Vector3 localVel = Quaternion.Inverse(interpRot) * interpVel;
            AvatarPoseMath.ExtractPlanarVelocity(
                hasAnim,
                avatar.NpcTargetSpeedMps,
                localVel.x,
                localVel.z,
                pose.Frame == CoordFrame.Boat,
                out avatar.NpcTargetForwardMps,
                out avatar.NpcTargetStrafeMps);
            avatar.NpcTargetVertMps = localVel.y;
            var head = Quaternion.Slerp(from.HeadRot, to.HeadRot, fraction);
            avatar.HeadWorldRot = pose.Boat != null ? pose.Boat.rotation * head : head;
            avatar.Hands = from.Hands;
            avatar.Sitting = (from.Hands & PlayerStateMsg.Sitting) != 0;
            if (!avatar.Sitting)
            {
                avatar.SittingLedge = false;
                avatar.LeanMode = SitGeometry.LeanMode.None;
            }
            else if ((from.SitFlags & PlayerStateMsg.SitLeanBack) != 0)
            {
                avatar.SittingLedge = false;
                avatar.LeanMode = SitGeometry.LeanMode.Back;
            }
            else if ((from.SitFlags & PlayerStateMsg.SitLeanRail) != 0)
            {
                avatar.SittingLedge = false;
                avatar.LeanMode = SitGeometry.LeanMode.Rail;
            }
            else
            {
                avatar.SittingLedge = (from.SitFlags & PlayerStateMsg.SitLedge) != 0;
                avatar.LeanMode = SitGeometry.LeanMode.None;
            }
            avatar.Drunk = SitGeometry.NormalizeDrunkFactor(from.Alcohol);
            avatar.LastSampleVel = from.Vel;
            avatar.HandR = (from.Hands & to.Hands & PlayerStateMsg.HandRight) != 0
                ? Vector3.Lerp(from.HandR, to.HandR, fraction) : from.HandR;
            avatar.HandL = (from.Hands & to.Hands & PlayerStateMsg.HandLeft) != 0
                ? Vector3.Lerp(from.HandL, to.HandL, fraction) : from.HandL;
            if ((from.Hands & PlayerStateMsg.Lying) != 0)
            {
                avatar.LieHead = from.LieHead;
                avatar.LieDir = from.LieDir;
            }
        }

        /// <summary>
        /// Players whose chosen NPC skin could not be built at avatar-creation time (no template)
        /// are shown with the temporary primitive fallback avatar. Periodically re-scan for a
        /// template and, once one is available, tear the fallback down so the next PlayerState
        /// rebuilds it with the proper NPC skin.
        /// </summary>
        private void RetryPendingNpcSkins()
        {
            if (_npcRetryAt.Count == 0) return;
            float now = Time.realtimeSinceStartup;

            List<uint> ready = null;
            foreach (var kv in _npcRetryAt)
            {
                if (now < kv.Value) continue;
                if (ready == null) ready = new List<uint>();
                ready.Add(kv.Key);
            }
            if (ready == null) return;

            NpcSkinLibrary.Scan(force: false); // rate-limited inside
            foreach (uint netId in ready)
            {
                if (!NpcSkinLibrary.CanBuild)
                {
                    _npcRetryAt[netId] = now + NpcRetrySec;
                    continue;
                }
                _npcRetryAt.Remove(netId);
                if (_remotes.TryGetValue(netId, out var a))
                {
                    Plugin.Logger.LogInfo("[PlayerSync] NPC template captured — rebuilding avatar NetId=" + netId);
                    DestroyRemoteAvatarGo(a);
                    _remotes.Remove(netId);
                }
            }
        }

        private static void DestroyRemoteAvatarGo(RemoteAvatar a)
        {
            if (a == null) return;
            a.ActionAudio.StopAll();
            a.AudioOcclusion.Reset();
            a.EmoteSource = null;
            a.EmoteFilter = null;
            a.ActionOverlays.Clear();
            a.BodyEffects.Clear();
            if (a.Rig != null) a.Rig.BodyEffects = null;
            if (a.Go != null)
            {
                a.Go.SetActive(false);
                Object.Destroy(a.Go);
                a.Go = null;
            }
        }

        private readonly HashSet<uint> _gone = new HashSet<uint>();

        /// <summary>Client: the host no longer lists this player. Its avatar goes and stays gone; the
        /// host does not give the same NetId to anyone else.</summary>
        public void ForgetRemote(uint netId)
        {
            _gone.Add(netId);
            RemoveRemote(netId);
        }

        public void RemoveRemote(uint netId)
        {
            if (_remotes.TryGetValue(netId, out var a))
            {
                DestroyRemoteAvatarGo(a);
                _remotes.Remove(netId);
            }
            _remoteAvatarFile.Remove(netId);
            _npcRetryAt.Remove(netId);
            _voiceOrigins.Remove(netId);
            _senderRelayState.Remove(netId);
            if (_distantPoseSentAt.Count > 0)
            {
                _distantPruneScratch.Clear();
                foreach (ulong key in _distantPoseSentAt.Keys)
                    if ((uint)(key >> 32) == netId || (uint)key == netId)
                        _distantPruneScratch.Add(key);
                for (int i = 0; i < _distantPruneScratch.Count; i++)
                    _distantPoseSentAt.Remove(_distantPruneScratch[i]);
                _distantPruneScratch.Clear();
            }
            RefreshNpcCollisions();
        }

        internal float GetRemoteAudioOcclusion(uint netId)
            => _remotes.TryGetValue(netId, out var a) ? a.AudioOcclusion.Value : 0f;

        public void PlayRemoteActionSound(PlayerSoundMsg msg)
        {
            if (msg == null || !_remotes.TryGetValue(msg.ActorNetId, out var a) || a.Go == null) return;
            if (msg.Kind == PlayerSoundKind.CheersClink && Time.unscaledTime - _lastCheersClinkAt < 1.2f) return;
            Transform headOrRoot = a.Head != null ? a.Head : a.Go.transform;
            float occ = !a.WaitingForFirstPose
                ? a.AudioOcclusion.EnsureFreshForImmediatePlay(a.NetId, GetAvatarShiftedHeadLocal(a), a.RenderedPose?.Boat, 25f)
                : 0f;
            a.ActionAudio.SetOcclusion(occ);
            a.ActionAudio.Play(headOrRoot, msg.Kind, msg.Flags, msg.Param, msg.ActorNetId);
            a.ActionOverlays.Notify((byte)msg.Kind, msg.Flags, msg.Param, Time.unscaledTime);
            if (msg.Kind == PlayerSoundKind.PipeInhale)
                a.BodyEffects.SetPipeInhale((msg.Flags & 1) != 0);
            else if (msg.Kind == PlayerSoundKind.PipeExhale)
                a.BodyEffects.TriggerPipeExhale(a.Go.transform, Mathf.Clamp(msg.Param / 25f, 0.25f, 5.5f));
            else if (msg.Kind == PlayerSoundKind.OarRow)
                a.BodyEffects.TriggerOarStroke();
        }

        public void Clear()
        {
            BoatAuthority.Instance?.Clear();
            DestroyLocalAvatar();
            foreach (var a in _remotes.Values)
            {
                DestroyRemoteAvatarGo(a);
            }
            _gone.Clear();
            _remotes.Clear();
            _remoteAvatarFile.Clear();
            _npcRetryAt.Clear();
            _voiceOrigins.Clear();
            _cachedEars = default;
            _hasCachedEars = false;
            _localPlayer = null;
            // The next session may run in a different world — drop the embarker too and let the very
            // next EnsureLocalPlayer re-resolve it immediately rather than after the retry interval.
            _emb = null;
            _embRetryAt = 0f;
            _embScanFrame = -1;
            // Re-arm the eager window: the next session starts by loading a world, which is exactly
            // when the embarker has to be found within a frame or two.
            _inWorldSince = -1f;
            _lastLocalBoat = null;
            _lastLocalBoatIndex = BoatLocator.NoBoat;
            _lastLocalBoatEpoch = -1;
            _lastLocalBoatSeenAt = 0f;
            _boatSurfaceValidUntil = 0f;
            _localCrouching = null;
            _renderCam = null;
            _renderCamAt = 0f;
            _audioListener = null;
            _audioListenerAt = 0f;
            _sendTimer = 0f;
            _haveLast = false;
            _haveYaw = false;
            _lastSentPose = default;
            _lastSentEmote = 0;
            _lastSentEmoteTick = 0L;
            _haveSentPose = false;
            _poseActiveUntil = 0f;
            _lastPoseSentAt = -999f;
            _senderRelayState.Clear();
            _distantPoseSentAt.Clear();
            _distantPruneScratch.Clear();
            _handProbe.Clear();
            _emote = EmoteId.None;
        }

        // -----------------------------------------------------------------
        // Helpers
        // -----------------------------------------------------------------

        /// <summary>
        /// Resolves the local player, upgrading from the camera fallback as soon as the real one exists.
        ///
        /// This used to return immediately whenever <c>_localPlayer</c> was set, which meant a camera
        /// fallback taken once (the player object appears only after a world finishes loading) stuck for
        /// the entire session — and, worse, left <c>_emb</c> null forever. With <c>_emb</c> null,
        /// <see cref="CurrentBoat"/> and <see cref="LocalPlayerBody"/> are permanently null too, so every
        /// pose went out in world frame with <c>BoatIndex = NoBoat</c> and the boat-correction carry
        /// could never fire. Now we keep looking until the embarker is found.
        /// </summary>
        private void EnsureLocalPlayer()
        {
            // Sampled BEFORE the resolved-check on purpose. This method short-circuits for the entire
            // time a player is resolved, so tracking the transition below it would never see the world
            // go away: on the second world of a session (the host reloads a save, a shipyard scene) the
            // eager window would still be marked spent from the first one, and the re-resolve would fall
            // back to 0.5 s polling across exactly the frames BoatSync needs the body.
            bool inWorld = false;
            try { inWorld = GameState.playing; } catch { }
            if (!inWorld) _inWorldSince = -1f;
            else if (_inWorldSince < 0f) _inWorldSince = Time.unscaledTime;

            if (_localPlayer != null && _emb != null) return;

            // At most one scene scan per frame. This is now reached from three places in the same frame
            // (SendLocalPose, ResolveLocalBoatNow, ResolveLocalPlayerBodyNow) and FindObjectOfType walks every
            // loaded object — the same hot-path cost BoatLocator was rewritten to remove.
            if (_embScanFrame == Time.frameCount) return;
            _embScanFrame = Time.frameCount;

            // Inside a freshly loaded world, retry EVERY frame for a short while: the window between the
            // world coming up and the player object existing is a frame or two, and it is exactly when
            // BoatSync engages the boat — a 0.5 s backoff there meant up to half a second of broadcasting
            // the camera's pose as the player, with no deck latched.
            //
            // But only for a while. If the embarker still isn't there after EmbEagerSec of a loaded
            // world it isn't coming (a mod conflict, a scene we don't understand), and scanning forever
            // at frame rate is a permanent, invisible frame cost — worse than the problem it solved.
            // Fall back to polling then, and at the menu, where the object legitimately does not exist.
            bool eager = inWorld && Time.unscaledTime - _inWorldSince <= EmbEagerSec;
            if (!eager)
            {
                if (Time.unscaledTime < _embRetryAt) return;
                _embRetryAt = Time.unscaledTime + EmbRetrySec;
            }

            var emb = Object.FindObjectOfType<PlayerEmbarkerNew>();
            if (emb != null && emb.playerObserver != null)
            {
                _emb = emb;
                // playerObserver lives in the render frame (same space as the camera);
                // playerController is in a different frame and must NOT be used here.
                if (_localPlayer != emb.playerObserver)
                {
                    _localPlayer = emb.playerObserver;
                    // The pose source just moved to a different transform — drop the velocity baseline
                    // so the first snapshot after the swap doesn't report a bogus jump.
                    _haveLast = false;
                    DumpHierarchy();
                }
                return;
            }

            if (_localPlayer == null && Camera.main != null)
                _localPlayer = Camera.main.transform;   // fallback before the player exists
        }

        /// <summary>
        /// Resolve the local player's deck RIGHT NOW and return it (see <see cref="LocalBoat"/>).
        ///
        /// Exists because the deck latch is refreshed from <c>Tick</c>, which is step 19 of the frame
        /// pipeline, while <c>BoatSync.ApplyRemote</c> — the thing that most needs to know whether we
        /// are standing on a deck it is about to teleport — is step 3. On a fresh join the boat can
        /// engage before <c>Tick</c> has ever latched anything, so BoatSync asks for an on-demand
        /// resolve instead of depending on step order (or guessing by proximity, which was worse).
        /// </summary>
        public Transform ResolveLocalBoatNow()
        {
            EnsureLocalPlayer();
            if (_localPlayer == null) return null;
            CurrentBoat();
            return _lastLocalBoat;
        }

        /// <summary>The boat the local player is currently standing on, or null.</summary>
        private Transform CurrentBoat()
        {
            // Embarked: the observer is a child of that hull and moves rigidly with it, so the pose is
            // boat-local whatever a ray finds under the feet (rigging and a jump included) and
            // whatever debugOutCurrentBoat names. A world-frame pose from a moving deck lags the
            // swell by the interpolation delay on every viewer.
            Transform embarked = EmbarkedHull();
            if (embarked != null)
            {
                LatchBoat(embarked);
                _lastLocalBoatSeenAt = Time.unscaledTime;
                // The grace below masks a flickering ray; a disembark is not a flicker.
                _boatSurfaceValidUntil = 0f;
                ReportGroundUnderEmbarked(embarked);
                return embarked;
            }

            // Not embarked. debugOutCurrentBoat is the hull of the embark zone entered last (the game
            // never clears it), and the ray says whether the player stands on that boat — the frames
            // before PlayerEmbark — or on the pier next to it.
            Transform boat = _emb != null ? _emb.debugOutCurrentBoat : null;
            int surface = 0;
            bool probed = false;
            if (boat != null)
            {
                surface = ProbeStandingSurface(boat, out _, out Transform deck);
                probed = true;
                if (surface > 0)
                {
                    // The deck under the feet can belong to another boat than the embark zone
                    // entered last: two boats side by side.
                    boat = deck;
                    LatchBoat(boat);
                    _lastLocalBoatSeenAt = Time.unscaledTime;
                    _boatSurfaceValidUntil = Time.unscaledTime + 1.0f;
                    return boat;
                }

                // From here on the question is about the deck confirmed last, which is not always
                // the hull the game reports (see above).
                Transform latched = _lastLocalBoat;
                if (latched != null && Time.unscaledTime < _boatSurfaceValidUntil)
                    return latched;

                // Nothing within reach under the feet, on the boat confirmed last: the shrouds or
                // a mast platform of a boat the game has disembarked the player from (it does so
                // on a touch of the pier). A longer ray finds that boat's deck below. It finds
                // none under a swimmer or under a player who jumped clear, and they must leave
                // the frame of a boat that sails on.
                if (latched != null && surface == 0 &&
                    ProbeStandingSurface(latched, out _, out Transform below, AloftRayM) > 0 && below == latched)
                {
                    _lastLocalBoatSeenAt = Time.unscaledTime;
                    return latched;
                }
            }

            // The latch (LocalBoat) outlives the boat frame: it is BoatSync's licence to carry the
            // player with a boat correction. Forget it on positive evidence of non-boat ground, or
            // when no deck has been confirmed for a while.
            if (_lastLocalBoat != null)
            {
                if (!probed) surface = ProbeStandingSurface(_lastLocalBoat);

                // Positive evidence of non-boat ground.
                bool ashore = surface < 0;

                // "No hit at all" reads as inconclusive: Sailwind's ocean has no walkable collider,
                // so a player who fell overboard and is swimming probes 0 forever.
                bool unconfirmedTooLong = Time.unscaledTime - _lastLocalBoatSeenAt > LatchStaleSec;

                if (ashore || unconfirmedTooLong)
                {
                    _lastLocalBoat = null;
                    _lastLocalBoatIndex = BoatLocator.NoBoat;
                    _lastLocalBoatEpoch = -1;
                }
            }
            _boatSurfaceValidUntil = 0f;

            return null;
        }

        /// <summary>
        /// The hull the game has embarked the local player on, or null. <c>PlayerEmbark</c> parents
        /// <c>playerObserver</c> to the hull and <c>PlayerDisembark</c> to the shifting world, so the
        /// observer's parent chain is the game's own answer.
        /// </summary>
        private Transform EmbarkedHull()
        {
            Transform body = _emb != null ? _emb.playerObserver : null;
            if (body == null) return null;
            // CurrentBoat runs several times a frame, and each locator lookup checks every boat.
            Transform parent = body.parent;
            if (_embarkedFrame == Time.frameCount && _embarkedParent == parent) return _embarkedHull;
            _embarkedFrame = Time.frameCount;
            _embarkedParent = parent;
            _embarkedHull = null;
            Transform reported = _emb.debugOutCurrentBoat;
            for (Transform cur = parent; cur != null; cur = cur.parent)
                if (cur == reported || BoatLocator.IndexOf(cur) != BoatLocator.NoBoat) { _embarkedHull = cur; break; }
            return _embarkedHull;
        }

        private int _embarkedFrame = -1;
        private Transform _embarkedParent, _embarkedHull;

        /// <summary>Taller than any mast in the game.</summary>
        private const float AloftRayM = 40f;

        private float _groundReportAt;
        private readonly HashSet<string> _groundReported = new HashSet<string>();

        /// <summary>
        /// Diagnostics only. The ray under an embarked player used to answer "not a boat" on a
        /// client's machine, and which collider it hit there was never found out. The frame no
        /// longer depends on it; this names the collider in the log, once for each.
        /// </summary>
        private void ReportGroundUnderEmbarked(Transform hull)
        {
            if (Time.unscaledTime < _groundReportAt) return;
            _groundReportAt = Time.unscaledTime + 5f;
            if (_groundReported.Count >= 16) return;
            if (ProbeStandingSurface(hull, out Collider ground, out _) >= 0 || ground == null) return;
            string path = BoatLocator.PathOf(ground.transform);
            if (!_groundReported.Add(path)) return;
            Plugin.Logger.LogInfo("[PlayerSync] embarked on '" + hull.name + "', but the ray under the feet says it is not a boat: '" +
                                  path + "' layer=" + ground.gameObject.layer + " tag=" + ground.tag);
        }

        /// <summary>
        /// Latch a confirmed deck. The cached index belongs to the boat it was read for: carried
        /// over to another hull, <see cref="ResolveBoatIndex"/> would send that hull's pose under
        /// the previous boat's index whenever the locator does not know the new one.
        /// </summary>
        private void LatchBoat(Transform boat)
        {
            if (_lastLocalBoat == boat) return;
            _lastLocalBoat = boat;
            _lastLocalBoatIndex = BoatLocator.NoBoat;
            _lastLocalBoatEpoch = -1;
        }

        private ushort ResolveBoatIndex(Transform boat)
        {
            if (boat == null) return BoatLocator.NoBoat;

            ushort index = BoatLocator.IndexOf(boat);
            if (index != BoatLocator.NoBoat)
            {
                _lastLocalBoat = boat;
                _lastLocalBoatIndex = index;
                _lastLocalBoatEpoch = BoatLocator.SetEpoch;
                return index;
            }

            // Avoid occasional NoBoat samples resetting the receiver's interpolation buffer while
            // the same confirmed deck is still active.
            //
            // Only while the boat set is unchanged (a change may mean a new scene).
            if (boat == _lastLocalBoat && _lastLocalBoatIndex != BoatLocator.NoBoat &&
                _lastLocalBoatEpoch == BoatLocator.SetEpoch)
                return _lastLocalBoatIndex;

            return BoatLocator.NoBoat;
        }

        private int ProbeStandingSurface(Transform boat) => ProbeStandingSurface(boat, out _, out _);

        /// <summary>
        /// What is under the feet: 1 a boat (<paramref name="deck"/> is its hull), -1 other
        /// ground, 0 nothing within <paramref name="range"/>.
        /// </summary>
        private int ProbeStandingSurface(Transform boat, out Collider ground, out Transform deck, float range = 3.0f)
        {
            ground = null;
            deck = null;
            if (boat == null || _localPlayer == null) return 0;
            try
            {
                Vector3 origin = _localPlayer.position + Vector3.up * 0.25f;
                int hitCount = Physics.RaycastNonAlloc(origin, Vector3.down, _surfaceHits, range, ~0, QueryTriggerInteraction.Ignore);
                RaycastHit[] hits = hitCount >= _surfaceHits.Length
                    ? Physics.RaycastAll(origin, Vector3.down, range, ~0, QueryTriggerInteraction.Ignore)
                    : _surfaceHits;
                if (hits != _surfaceHits) hitCount = hits != null ? hits.Length : 0;
                if (hitCount <= 0) return 0;

                float bestDist = float.MaxValue;
                Collider bestCol = null;
                for (int i = 0; i < hitCount; i++)
                {
                    var hit = hits[i];
                    var col = hit.collider;
                    if (col == null || col.isTrigger) continue;
                    if (hit.distance >= bestDist) continue;
                    if (col.transform == _localPlayer || col.transform.IsChildOf(_localPlayer)) continue;
                    if (col.GetComponentInParent<PickupableItem>() != null) continue;
                    bestDist = hit.distance;
                    bestCol = col;
                }
                if (bestCol != null)
                {
                    ground = bestCol;
                    deck = SurfaceHull(bestCol.transform, boat);
                    return deck != null ? 1 : -1;
                }
            }
            catch (System.Exception e)
            {
                Plugin.Logger.LogWarning("[PlayerSync] standing surface probe: " + e.Message);
            }
            return 0;
        }

        /// <summary>
        /// The hull a surface belongs to, or null for ground that is not a boat. A boat tag with no
        /// known hull above it (the static walk copy is not under the hull) counts as
        /// <paramref name="boat"/>, the one the caller asked about.
        /// </summary>
        private static Transform SurfaceHull(Transform t, Transform boat)
        {
            bool tagged = false;
            for (Transform cur = t; cur != null; cur = cur.parent)
            {
                if (cur == boat || BoatLocator.IndexOf(cur) != BoatLocator.NoBoat) return cur;
                if (cur.CompareTag("Boat") || cur.CompareTag("WalkColBoat")) tagged = true;
            }
            return tagged ? boat : null;
        }

        private void ApplyAvatarPolish(RemoteAvatar a)
        {
            if (a.Go == null) return;

            // Лежащий в койке лежит прямо: без шага, приседа, наклона взгляда и рук.
            bool lying = (a.Hands & PlayerStateMsg.Lying) != 0;
            AvatarVisualOffsetDriver offset = a.Rig != null ? a.Rig.Offset : null;
            if (offset != null)
            {
                var pose = a.RenderedPose;
                offset.Lying = lying && pose != null;
                offset.Sitting = a.Sitting && !lying;
                offset.LeanMode = (a.Sitting && !lying) ? a.LeanMode : SitGeometry.LeanMode.None;
                if (offset.Lying)
                {
                    // Койка задана в кадре лодки или мира; драйверу она нужна относительно корня
                    // аватара. Обе стороны берутся в одном кадре, поэтому задержка интерполяции
                    // корня в результат не попадает.
                    Transform root = a.Go.transform;
                    Quaternion inv = Quaternion.Inverse(root.rotation);
                    offset.LieHead = inv * (pose.Net.ToWorldPos(a.LieHead) - root.position);
                    offset.LieDir = inv * (pose.Net.ToWorldRot(Quaternion.identity) * a.LieDir);
                }
                offset.LieUp = pose?.Boat;
            }

            // A player whose packets stopped keeps its last speed; it must not keep on stepping.
            bool silent = lying || a.Sitting || Time.unscaledTime - a.StateAt > StepStateMaxAge;
            Vector3 navRightW = Vector3.zero, navLeftW = Vector3.zero, navLookW = Vector3.zero;
            bool chartNav = !lying && !a.Sitting && (silent ? 0f : a.NpcTargetSpeedMps) < 0.45f &&
                            ChartSync.Instance != null &&
                            ChartSync.Instance.TryGetNavigatorPose(a.NetId, a.Go.transform.position, out navRightW, out navLeftW, out navLookW, out _);
            Quaternion effectiveHeadRot = a.HeadWorldRot;
            float navPitch = 0f, navYaw = 0f;
            if (chartNav)
            {
                Vector3 eyeAnchor = a.Head != null ? a.Head.position : (a.Go.transform.position + a.Go.transform.up * 1.45f);
                Vector3 toChart = navLookW - eyeAnchor;
                if (toChart.sqrMagnitude > 1e-4f)
                {
                    Vector3 dir = toChart.normalized;
                    effectiveHeadRot = Quaternion.LookRotation(dir, a.Go.transform.up);
                    Vector3 localDir = Quaternion.Inverse(a.Go.transform.rotation) * dir;
                    navPitch = Mathf.Clamp(Mathf.Asin(Mathf.Clamp(localDir.y, -1f, 1f)) * Mathf.Rad2Deg, -42f, 45f);
                    navYaw = Mathf.Clamp(Mathf.Atan2(localDir.x, localDir.z) * Mathf.Rad2Deg, -55f, 55f);
                }
            }

            float rawVoiceLevel = 0f;
            bool voiceShout = false;
            bool voiceUnderwater = false;
            VoiceSync voice = CoopBehaviour.Instance?.Voice;
            bool voiceAllowed = !lying && voice != null && voice.IsPeerAudibleEnabled(a.NetId);
            bool hasVoice = voiceAllowed && voice.TryGetPeerVoiceVisual(a.NetId, out rawVoiceLevel, out voiceShout, out voiceUnderwater);
            float voiceDt = Mathf.Clamp(Time.unscaledDeltaTime, 1e-4f, 0.25f);
            VoiceAvatarVisuals.AdvanceState(
                ref a.VoiceVisual,
                voiceAllowed,
                hasVoice ? rawVoiceLevel : 0f,
                voiceShout,
                hasVoice && voiceUnderwater,
                voiceDt,
                out bool visualShout,
                out bool visualUnderwater);

            float voicePitch = 0f, voiceRoll = 0f, voiceYaw = 0f;
            if (!lying && a.VoiceVisual.Envelope > 0.015f)
            {
                VoiceAvatarVisuals.ComputeHeadMotion(
                    a.VoiceVisual.Envelope, visualShout, Time.unscaledTime, (a.NetId * 1.37f) % 6.283f,
                    out voicePitch, out voiceRoll, out voiceYaw);
            }

            if (!chartNav && a.SkeletalHead)
            {
                if (lying)
                {
                    effectiveHeadRot = a.Go.transform.rotation;
                }
                else
                {
                    float clampedHeadPitch = Mathf.Clamp(LookPitch(a), -38f, 48f);
                    float maxHeadYaw = a.Sitting ? 75f : 65f;
                    float clampedHeadYaw = Mathf.Clamp(LookYaw(a), -maxHeadYaw, maxHeadYaw);
                    effectiveHeadRot = a.Go.transform.rotation *
                        Quaternion.Euler(0f, clampedHeadYaw, 0f) *
                        Quaternion.Euler(-clampedHeadPitch + voicePitch, voiceYaw, voiceRoll);
                }
            }

            ApplyVisualOffset(a);
            Vector3 occAnchor = GetAvatarShiftedHeadLocal(a);
            float voiceOccRange = voice != null ? voice.GetPeerOcclusionRange(a.NetId) : 0f;
            float crewOccRange = Plugin.Cfg.CrewSoundsVolume.Value > 0.001f ? 25f : 0f;
            float emoteOccRange = (a.EmoteSource != null && a.EmoteSource.isPlaying && Plugin.Cfg.EmoteVoiceVolume.Value > 0.001f)
                ? 150f
                : 0f;
            float maxOccRange = Mathf.Max(Mathf.Max(voiceOccRange, crewOccRange), emoteOccRange);
            float avatarOcc = a.AudioOcclusion.Update(
                a.NetId,
                occAnchor,
                a.RenderedPose?.Boat,
                maxOccRange,
                Mathf.Max(Time.unscaledDeltaTime, 0.0001f));
            a.ActionAudio.SetOcclusion(avatarOcc);
            EmoteAudio.RefreshRemote(a.EmoteSource, ref a.EmoteFilter, avatarOcc);
            bool? phaseStep = a.NpcLoco != null && a.NpcLoco.Ready ? (bool?)a.NpcLoco.ConsumeStepTrigger() : null;
            a.Steps.Tick(a.Go.transform, a.Hands, silent ? 0f : a.NpcTargetSpeedMps, a.LastSampleVel.y, Time.deltaTime, a.ActionAudio, avatarOcc, phaseStep);
            a.ActionAudio.Tick(a.Go.transform);
            a.BodyEffects.SetWetFactor(a.Steps.WetFactor);
            a.BodyEffects.Tick(
                a.NetId,
                a.Go.transform,
                a.Body,
                a.Head,
                effectiveHeadRot,
                a.Rig != null && a.Rig.Ik != null ? a.Rig.Ik.RightHand : null,
                a.RenderedPose?.Boat,
                silent ? 0f : a.NpcTargetSpeedMps,
                lying,
                a.VoiceVisual.Envelope,
                visualShout,
                visualUnderwater,
                CoopSettingsLogic.ClampVoiceWavesMode(Plugin.Cfg.VoiceVisualMode.Value));

            if (a.NpcLoco != null)
            {
                bool pureSitNpc = !lying && a.Sitting && a.LeanMode == SitGeometry.LeanMode.None;
                bool inWater = StepSignal.Swims(a.Hands);
                bool grounded = StepSignal.Ground(a.Hands) != StepGround.None;
                ShipItem heldRemote = ItemSync.Instance?.HeldItemOf(a.NetId);
                ComputeDeckTilt(a.RenderedPose?.Boat, a.Go.transform, out float deckRoll, out float deckPitch);

                a.NpcLoco.SetPlanarVelocity(
                    (lying || a.Sitting || silent) ? 0f : a.NpcTargetForwardMps,
                    (lying || a.Sitting || silent) ? 0f : a.NpcTargetStrafeMps);
                a.NpcLoco.TargetVerticalMps = (lying || a.Sitting || silent) ? 0f : a.NpcTargetVertMps;
                a.NpcLoco.InWater = !lying && inWater;
                a.NpcLoco.Grounded = lying || a.Sitting || silent || !a.HasLastRecvSample || grounded;
                a.NpcLoco.Lying = lying;
                a.NpcLoco.KnockedDown = lying && StepSignal.IsKnockedDown(a.Hands);
                a.NpcLoco.DeckRollDeg = deckRoll;
                a.NpcLoco.DeckPitchDeg = deckPitch;
                a.NpcLoco.TargetCarryHeavy = (!lying && !a.Sitting && heldRemote != null && heldRemote.big) ? 1f : 0f;
                a.NpcLoco.ActionOverlays = a.ActionOverlays;
                a.NpcLoco.TargetCrouch = (lying || a.Sitting) ? 0f : a.AnimTargetCrouch;
                a.NpcLoco.TargetSit = pureSitNpc ? 1f : 0f;
                a.NpcLoco.TargetSitLedge = (pureSitNpc && a.SittingLedge) ? 1f : 0f;
                a.NpcLoco.TargetLeanBack = (!lying && a.Sitting && a.LeanMode == SitGeometry.LeanMode.Back) ? 1f : 0f;
                a.NpcLoco.TargetLeanRail = (!lying && a.Sitting && a.LeanMode == SitGeometry.LeanMode.Rail) ? 1f : 0f;
                a.NpcLoco.TargetChartLean = chartNav ? 1f : 0f;
                a.NpcLoco.TargetDrunk = lying ? 0f : a.Drunk;
                a.NpcLoco.TargetTurn = (lying || a.Sitting || silent) ? 0f : a.AnimTargetTurn;
                if (chartNav)
                {
                    a.NpcLoco.TargetPitch = navPitch;
                    a.NpcLoco.TargetYaw = navYaw;
                }
                else
                {
                    float maxYaw = a.Sitting ? 75f : 65f;
                    a.NpcLoco.TargetPitch = lying ? 0f : Mathf.Clamp(LookPitch(a), -38f, 48f);
                    a.NpcLoco.TargetYaw = lying ? 0f : Mathf.Clamp(LookYaw(a), -maxYaw, maxYaw);
                }
                a.NpcLoco.VoicePitch = voicePitch;
                a.NpcLoco.VoiceRoll = voiceRoll;
                a.NpcLoco.VoiceYaw = voiceYaw;
            }

            if (a.NpcFitPending) FitNpcBody(a);

            bool suppressHandsForLie = lying || (offset != null && offset.LieBlend > 0.25f);
            bool emoteTookHand = false;
            bool showOfferCoin = false;
            AvatarArmIk ik = a.Rig != null ? a.Rig.Ik : null;
            if (ik != null)
            {
                bool right = !suppressHandsForLie && (a.Hands & PlayerStateMsg.HandRight) != 0;
                bool left = !suppressHandsForLie && (a.Hands & PlayerStateMsg.HandLeft) != 0;
                Vector3 rightTarget = a.HandR, leftTarget = a.HandL;
                bool rightEmote = false, leftEmote = false;
                bool rightHasWrist = false, leftHasWrist = false;
                AvatarPoseMath.BoneEuler rightWrist = default, leftWrist = default;

                // Жест берёт только те руки, которыми пользуется; вторая остаётся на предмете.
                EmotePose pose;
                if (!suppressHandsForLie && a.Emote != EmoteId.None &&
                    EmoteCatalog.Evaluate(a.Emote, (_net.Clock.ServerTick - a.EmoteTick) / 1000f, LookPitch(a), out pose))
                {
                    if (pose.Right)
                    {
                        right = rightEmote = true;
                        rightTarget = pose.RightArm;
                        rightHasWrist = pose.HasRightWrist;
                        rightWrist = pose.RightWrist;
                    }
                    if (pose.Left)
                    {
                        left = leftEmote = true;
                        leftTarget = pose.LeftArm;
                        leftHasWrist = pose.HasLeftWrist;
                        leftWrist = pose.LeftWrist;
                    }
                    ik.SetBodyAccent(in pose.SpineAdd, in pose.HeadAdd, pose.ShrugLift);
                }
                else
                {
                    ik.ClearBodyAccent();
                }
                emoteTookHand = rightEmote || leftEmote;
                bool rightRelative = rightEmote, leftRelative = leftEmote;
                bool rightSmooth = rightEmote, leftSmooth = leftEmote;

                if (chartNav && !suppressHandsForLie)
                {
                    if (!rightEmote) { right = true; rightTarget = a.Go.transform.InverseTransformPoint(navRightW); rightSmooth = true; }
                    if (!leftEmote) { left = true; leftTarget = a.Go.transform.InverseTransformPoint(navLeftW); leftSmooth = true; }
                }
                else if (!suppressHandsForLie && a.VoiceVisual.ShoutCupHold > 0.001f)
                {
                    float cupYaw = a.NpcLoco != null ? a.NpcLoco.TargetYaw : 0f;
                    if (VoiceAvatarVisuals.TryGetShoutCupHand(
                        true,
                        lying,
                        chartNav,
                        emoteTookHand,
                        AvatarBodyEffects.IsHoldingTwoHandedEyeItem(a.NetId),
                        right,
                        left,
                        LookPitch(a),
                        out bool cupRight,
                        out float cx,
                        out float cy,
                        out float cz,
                        cupYaw))
                    {
                        if (cupRight)
                        {
                            right = rightRelative = rightSmooth = true;
                            rightTarget = new Vector3(cx, cy, cz);
                            rightHasWrist = true;
                            rightWrist = new AvatarPoseMath.BoneEuler(-24f, -35f, -15f);
                        }
                        else
                        {
                            left = leftRelative = leftSmooth = true;
                            leftTarget = new Vector3(cx, cy, cz);
                            leftHasWrist = true;
                            leftWrist = new AvatarPoseMath.BoneEuler(-24f, 35f, 15f);
                        }
                    }
                }

                ik.SetTarget(true, right, rightTarget, rightRelative, rightSmooth, rightHasWrist, rightWrist);
                ik.SetTarget(false, left, leftTarget, leftRelative, leftSmooth, leftHasWrist, leftWrist);
                showOfferCoin = rightEmote && a.Emote == EmoteId.Offer;
            }

            if (a.Rig != null)
            {
                a.Rig.OwnerAvatar = a;
                a.Rig.NetId = a.NetId;
                a.Rig.BodyEffects = a.BodyEffects;
                a.Rig.HeadTransform = a.Head;
                a.Rig.HeadWorldRot = effectiveHeadRot;
                a.Rig.Lying = lying;
                a.Rig.EmoteActive = emoteTookHand;
                a.Rig.ShowOfferCoin = showOfferCoin;
            }
            else if (a.Coin != null)
            {
                ShowCoin(a, null, false);
            }

            if (a.Head != null && !a.SkeletalHead && !lying)
            {
                Quaternion localHead = Quaternion.Inverse(a.Go.transform.rotation) * effectiveHeadRot;
                if (Mathf.Abs(voicePitch) > 0.01f || Mathf.Abs(voiceYaw) > 0.01f || Mathf.Abs(voiceRoll) > 0.01f)
                    localHead = localHead * Quaternion.Euler(voicePitch, voiceYaw, voiceRoll);
                float headDt = Mathf.Max(Time.unscaledDeltaTime, 1e-4f);
                float headBlend = 1f - Mathf.Pow(0.65f, headDt * 60f);
                a.Head.localRotation = Quaternion.Slerp(a.Head.localRotation, localHead, headBlend);
            }

            if (a.NetId != 0u && !a.WaitingForFirstPose)
            {
                Vector3 headLocal = GetAvatarShiftedHeadLocal(a);
                _voiceOrigins[a.NetId] = new CachedVoiceOrigin
                {
                    LocalPos = headLocal,
                    RealPos = CoordSpace.LocalToReal(headLocal),
                };
            }

        }

        /// <summary>Наклон взгляда удалённого игрока относительно его корпуса, градусы (вверх — плюс).</summary>
        private static float LookPitch(RemoteAvatar a)
        {
            Vector3 localLook = Quaternion.Inverse(a.Go.transform.rotation) * (a.HeadWorldRot * Vector3.forward);
            return Mathf.Asin(Mathf.Clamp(localLook.y, -1f, 1f)) * Mathf.Rad2Deg;
        }

        private static float LookYaw(RemoteAvatar a)
        {
            Vector3 localLook = Quaternion.Inverse(a.Go.transform.rotation) * (a.HeadWorldRot * Vector3.forward);
            Vector3 flat = new Vector3(localLook.x, 0f, localLook.z);
            if (flat.sqrMagnitude < 1e-4f) return 0f;
            return Mathf.Atan2(flat.x, flat.z) * Mathf.Rad2Deg;
        }

        private static void ComputeDeckTilt(Transform boat, Transform avatarRoot, out float deckRollDeg, out float deckPitchDeg)
        {
            if (boat == null || avatarRoot == null)
            {
                deckRollDeg = 0f;
                deckPitchDeg = 0f;
                return;
            }
            Vector3 localWorldUp = avatarRoot.InverseTransformDirection(Vector3.up);
            if (localWorldUp.y <= 0.1f)
            {
                deckRollDeg = 0f;
                deckPitchDeg = 0f;
                return;
            }
            deckRollDeg = Mathf.Clamp(Mathf.Atan2(localWorldUp.x, localWorldUp.y) * Mathf.Rad2Deg, -20f, 20f);
            deckPitchDeg = Mathf.Clamp(-Mathf.Atan2(localWorldUp.z, localWorldUp.y) * Mathf.Rad2Deg, -20f, 20f);
        }

        private void ApplyVisualOffset(RemoteAvatar a)
        {
            if (a.Rig != null && a.Rig.Offset != null) return;
            if (a.Body == null || a.Body == a.Go.transform) return;
            a.Body.localPosition = new Vector3(0f, a.VisualOffsetY, 0f);
            a.Body.localRotation = Quaternion.identity;
        }

        private void UpdateAnimatorTargets(RemoteAvatar a, in PlayerPoseSample msg)
        {
            // Предпочитаем скорость, снятую у отправителя относительно опоры. Вывод из Vel остаётся
            // запасным путём (мир у отправителя ещё не поднялся) и врёт на ходу под парусом: в кадре
            // движущегося корпуса ход лодки неотличим от шага человека — см. PlayerStateMsg.
            float speed;
            if (msg.HasLocalAnim)
            {
                speed = msg.MoveSpeed;
            }
            else
            {
                Vector3 planarVel = msg.Vel;
                planarVel.y = 0f; // ignore camera/head bob and small deck height corrections
                speed = planarVel.magnitude;
            }

            if (a.AnimMoving)
            {
                if (speed < 0.08f) a.AnimMoving = false;
            }
            else
            {
                if (speed > 0.18f) a.AnimMoving = true;
            }
            a.NpcTargetSpeedMps = a.AnimMoving ? Mathf.Clamp(speed, 0f, 6f) : 0f;
            Vector3 localVel = Quaternion.Inverse(msg.Rot) * msg.Vel;
            AvatarPoseMath.ExtractPlanarVelocity(
                msg.HasLocalAnim,
                a.NpcTargetSpeedMps,
                localVel.x,
                localVel.z,
                msg.Frame == CoordFrame.Boat,
                out a.NpcTargetForwardMps,
                out a.NpcTargetStrafeMps);
            a.NpcTargetVertMps = localVel.y;
            a.AnimTargetCrouch = msg.Crouch ? 1f : 0f;

            // Поворот — та же история, что и скорость: разность передаваемых Rot в кадре корпуса
            // считает рыскание судна поворотом человека. Есть замер у источника — берём его.
            if (msg.HasLocalAnim)
            {
                a.AnimTargetTurn = Mathf.Abs(msg.TurnRate) < 15f
                    ? 0f
                    : Mathf.Clamp(msg.TurnRate / 180f, -1f, 1f);
                a.LastAnimRot = msg.Rot;
                a.LastAnimTick = msg.Tick;
                a.LastAnimFrame = msg.Frame;
                a.HasAnimSnapshot = true;
                return;
            }

            if (!a.HasAnimSnapshot || a.LastAnimFrame != msg.Frame)
            {
                a.LastAnimRot = msg.Rot;
                a.LastAnimTick = msg.Tick;
                a.LastAnimFrame = msg.Frame;
                a.HasAnimSnapshot = true;
                a.AnimTargetTurn = 0f;
                return;
            }

            float secs = (msg.Tick - a.LastAnimTick) / 1000f;
            if (secs > 0.0001f)
            {
                Vector3 prevForward = a.LastAnimRot * Vector3.forward;
                Vector3 nextForward = msg.Rot * Vector3.forward;
                float yawPerSec = Vector3.SignedAngle(prevForward, nextForward, Vector3.up) / secs;
                a.AnimTargetTurn = Mathf.Abs(yawPerSec) < 15f ? 0f : Mathf.Clamp(yawPerSec / 180f, -1f, 1f);
            }

            a.LastAnimRot = msg.Rot;
            a.LastAnimTick = msg.Tick;
            a.LastAnimFrame = msg.Frame;
        }

        private bool IsLocalCrouching()
        {
            try
            {
                if (_localCrouching == null)
                    _localCrouching = Object.FindObjectOfType<PlayerCrouching>();

                if (_localCrouching == null) return false;

                _lastLocalCrouchHeight = _localCrouching.GetCurrentHeadHeight();
                if (RefCrouching != null)
                {
                    bool crouching = RefCrouching(_localCrouching);
                    return crouching || (_lastLocalCrouchHeight > 0.001f && _lastLocalCrouchHeight < 0.6f);
                }
                if (CrouchingField != null)
                {
                    bool crouching = (bool)CrouchingField.GetValue(_localCrouching);
                    return crouching || (_lastLocalCrouchHeight > 0.001f && _lastLocalCrouchHeight < 0.6f);
                }

                return _lastLocalCrouchHeight > 0.001f && _lastLocalCrouchHeight < 0.6f;
            }
            catch (System.Exception e)
            {
                Plugin.Logger.LogWarning("[PlayerSync] Failed to read crouch state: " + e.Message);
                return false;
            }
        }

        /// <summary>One-time hierarchy dump to understand which transform = visible player.</summary>
        private void DumpHierarchy()
        {
            if (_dumped) return;
            _dumped = true;
            Vector3 P(Transform t) => t != null ? t.position : Vector3.zero;
            Plugin.Logger.LogInfo("[PlayerSync] HIER observer@" + P(_emb.playerObserver).ToString("F1") +
                " controller@" + P(_emb.playerController).ToString("F1") +
                " shiftingWorld@" + P(_emb.shiftingWorld).ToString("F1") +
                " curBoat=" + (_emb.debugOutCurrentBoat != null ? _emb.debugOutCurrentBoat.name : "null") +
                "@" + P(_emb.debugOutCurrentBoat).ToString("F1"));

            var cam = PickRenderCamera();
            if (cam != null)
            {
                string chain = "";
                var t = cam.transform;
                for (int i = 0; i < 6 && t != null; i++) { chain += t.name + " < "; t = t.parent; }
                Plugin.Logger.LogInfo("[PlayerSync] HIER cam=" + cam.name + "@" + cam.transform.position.ToString("F1") +
                    " parents: " + chain);
            }
        }

        private Camera _renderCam;
        private float _renderCamAt;
        private AudioListener _audioListener;
        private float _audioListenerAt;

        private AudioListener PickAudioListener()
        {
            float now = Time.unscaledTime;
            if (_audioListener != null && _audioListener.isActiveAndEnabled && now < _audioListenerAt)
                return _audioListener;
            _audioListenerAt = now + 0.5f;
            try { _audioListener = Object.FindObjectOfType<AudioListener>(); }
            catch { _audioListener = null; }
            return (_audioListener != null && _audioListener.isActiveAndEnabled) ? _audioListener : null;
        }

        /// <summary>The highest-depth enabled camera — usually the one drawing the main view.</summary>
        internal Camera PickRenderCamera()
        {
            float now = Time.unscaledTime;
            if (_renderCam != null && _renderCam.isActiveAndEnabled && now < _renderCamAt) return _renderCam;
            Camera main = Camera.main;
            if (main != null) { _renderCam = main; _renderCamAt = now + 0.5f; return main; }
            Camera best = null;
            foreach (var c in Camera.allCameras)
                if (c.enabled && c.targetTexture == null && (best == null || c.depth > best.depth)) best = c;
            _renderCam = best;
            _renderCamAt = now + 0.5f;
            return best;
        }
    }
}
