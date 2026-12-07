using System.Collections.Generic;
using System.Reflection;
using SailwindCoop.Net;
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
            public Animator Animator;
            public AvatarPoseDriver PoseDriver;
            public readonly List<PoseSegment> Poses = new List<PoseSegment>();
            public readonly SupportHistory<PlayerStateMsg> History = new SupportHistory<PlayerStateMsg>(m => m.Tick,
                (a, b) => a.Frame == b.Frame && (a.Frame != CoordFrame.Boat || a.BoatIndex == b.BoatIndex));
            public PoseSegment RenderedPose;
            public int PoseAppliedFrame = -1;
            public readonly PlayerPlaybackClock Playback = new PlayerPlaybackClock();
            public int PlaybackFrame = -1;
            public double PlaybackTick;
            public Quaternion HeadWorldRot = Quaternion.identity;
            public bool HeadDrivenByAnimator;
            public float AnimSpeed;
            public float AnimTurn;
            public float AnimCrouch;
            public float AnimTargetSpeed;
            public float NpcTargetSpeedMps;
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
            public bool HasSpeedParam;
            public bool HasTurnParam;
            public bool HasCrouchFloatParam;
            public bool HasCrouchBoolParam;
            public bool HasIsCrouchingParam;
            public float VisualOffsetY;
            public NpcLocomotionDriver NpcLoco;   // procedural gait for NPC-skin avatars (no Animator)
            public bool NpcFitPending;            // one-time feet-on-deck fit awaiting valid bounds
            public AvatarRigDriver Rig;           // owns the arm IK; null on the primitive fallback
            public string AppliedAvatarSignature; // resolved NPC signature currently rendered (for in-place restyle & collision refresh)
            public bool AppliedNpcFemale;
            public bool AppliedNpcLegacy;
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
            public VoiceAvatarVisuals.VoiceVisualState VoiceVisual;
            public AvatarSitDriver SitDriver;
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
            public readonly SnapshotBuffer<PlayerStateMsg> Details = new SnapshotBuffer<PlayerStateMsg>(m => m.Tick, 32);

            public PoseSegment(PlayerStateMsg first)
            {
                Frame = first.Frame;
                BoatIndex = first.BoatIndex;
                Start = LastTick = first.Tick;
            }

            public bool Matches(PlayerStateMsg msg) => Frame == msg.Frame && (Frame != CoordFrame.Boat || BoatIndex == msg.BoatIndex);

            public void Push(PlayerStateMsg msg)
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
                    Net.ToWorldRot = q => boat.rotation * q;
                    Net.ToWorldOffset = boat.TransformVector;
                }
                return true;
            }
        }
        private readonly CoopNet _net;
        private readonly Dictionary<uint, RemoteAvatar> _remotes = new Dictionary<uint, RemoteAvatar>();
        // Per-file bundle cache so two players can use different avatar*.bundle at the same time.
        private readonly Dictionary<string, AssetBundle> _bundleCache = new Dictionary<string, AssetBundle>();
        private readonly Dictionary<string, GameObject> _prefabCache = new Dictionary<string, GameObject>();
        // netId -> bundle file name the remote player chose (default = avatar.bundle).
        private readonly Dictionary<uint, string> _remoteAvatarFile = new Dictionary<uint, string>();
        // netId -> next retry time (realtime) for players whose NPC skin could not be built yet
        // (no template captured) and who are temporarily shown with the fallback bundle avatar.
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
        private const float StepStateMaxAge = 0.5f;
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
        private static readonly RaycastHit[] _surfaceHits = new RaycastHit[128];
        private static readonly int AnimSpeedHash = Animator.StringToHash("Speed");
        private static readonly int AnimTurnHash = Animator.StringToHash("Turn");
        private static readonly int AnimCrouchHash = Animator.StringToHash("Crouch");
        private static readonly int AnimIsCrouchingHash = Animator.StringToHash("IsCrouching");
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
                if (best.Animator == null) return "—";
                return "Speed " + best.AnimSpeed.ToString("0.00") +
                       " -> " + best.AnimTargetSpeed.ToString("0.0") +
                       ", Turn " + best.AnimTurn.ToString("0.00") +
                       ", Crouch " + best.AnimCrouch.ToString("0.00") +
                       " -> " + best.AnimTargetCrouch.ToString("0.0") +
                       ", param " + (best.HasCrouchFloatParam ? "float" : best.HasCrouchBoolParam ? "bool" : best.HasIsCrouchingParam ? "IsCrouching" : "NO") +
                       ", moving " + (best.AnimMoving ? "YES" : "—") + HandsText(best);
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

        public PlayerSync(CoopNet net) { _net = net; }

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
            _handProbe.Clear();
            _emote = EmoteId.None;
            foreach (var b in _bundleCache.Values)
                if (b != null) b.Unload(false);
            _bundleCache.Clear();
            _prefabCache.Clear();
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
