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
    /// Sends local poses on the admitted session; WorldServer relays them to the current bubble.
    /// Remote avatars interpolate between samples in their world or boat-local frame.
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
            public float PoseAppliedAt = float.NegativeInfinity;
            public readonly PlayerPlaybackClock Playback = new PlayerPlaybackClock();
            public double LastClockOffset;
            public double LastCaptureAge;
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
            public int UnsoldHeldPrefab;          // > 0 while remote player holds an unbought shop item
            public Vector3 UnsoldHeldPos;         // item position in the avatar root's frame
            public Quaternion UnsoldHeldRot = Quaternion.identity;
            public int UnsoldHeldBuiltPrefab;
            public GameObject UnsoldHeldGo;
            public Vector3 UnsoldHeldBaseScale = Vector3.one;
            public bool UnsoldHeldIsBig;
            public GameObject Coin;               // shown in the hand while the player offers money
            public EmoteId Emote;
            public long EmoteTick;                // host-clock start of the current emote
            public long EmoteVoicedTick;          // start tick of the emote whose shout was played
            public long? PendingEmoteVoiceTick;
            public long EmoteSoundTick;
            public EmoteId LastDanceEmote;
            public float LastDancePhase01 = -1f;
            public bool PendingDanceStep;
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
            public LocalAvatarRenderers Renderers; // body only, captured before belts, coins and effects are attached
            public bool InsideCamera;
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
        private readonly NetClock _clock;
        private readonly Dictionary<uint, RemoteAvatar> _remotes = new Dictionary<uint, RemoteAvatar>();
        // NetIds survive a bubble departure and avatar rebuild. Keep their high-water marks
        // until session teardown so a delayed packet cannot recreate an older avatar.
        private readonly Dictionary<uint, uint> _lastPoseSequences = new Dictionary<uint, uint>();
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
        private PlayerPoseSender _poseSender;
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

        public EmoteId ActiveLocalEmote => _emote;

        /// <summary>Triggers a local-only synthesized overlay (e.g. dice table reaction) on a local or remote avatar.</summary>
        public void NotifyAvatarOverlay(uint netId, byte overlayKind)
        {
            float now = Time.unscaledTime;
            uint localId = SessionGateway.LocalNetId();
            if (netId == 0u || (localId != 0u && netId == localId))
            {
                _localActionOverlays.Notify(overlayKind, 0, 0, now);
                return;
            }
            if (_remotes.TryGetValue(netId, out RemoteAvatar a) && a != null)
                a.ActionOverlays.Notify(overlayKind, 0, 0, now);
        }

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
            uint myId = SessionGateway.LocalNetId();
            if (myId != 0u && netId == myId) return LocalBoatIndex;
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
        public Transform LocalBoat => CoopBehaviour.Instance?.AdminFreeBodyDetached==true?null:_lastLocalBoat;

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

        /// <summary>
        /// Appends hull-local positions (same frame as vanilla <c>Refs.observerMirror.localPosition</c>)
        /// of all placed remote players currently aboard <paramref name="boatRoot"/>.
        /// Used by <see cref="BoatMass"/> integration so crewmates weigh the same 160 kg as the local player.
        /// </summary>
        internal void CollectRemoteDeckPositions(Transform boatRoot, List<Vector3> into)
        {
            if (boatRoot == null || into == null) return;
            bool coordReady = CoordSpace.Ready;
            Vector3 zeroLocal = coordReady ? CoordSpace.RealToLocal(Vector3.zero) : Vector3.zero;
            foreach (var a in _remotes.Values)
            {
                var pose = a.RenderedPose;
                if (a.Go == null || !a.Go.activeInHierarchy || pose == null ||
                    pose.Frame != CoordFrame.Boat || a.WaitingForFirstPose || pose.Boat == null)
                    continue;
                if (pose.Boat.parent != boatRoot && !pose.Boat.IsChildOf(boatRoot))
                    continue;
                Transform hull = pose.Boat;
                while (hull.parent != null && hull.parent != boatRoot)
                    hull = hull.parent;
                Vector3 pos = a.Go.transform.position;
                if (coordReady)
                    pos += zeroLocal - a.PlacedZeroLocal;
                into.Add(hull.InverseTransformPoint(pos));
            }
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

        internal static Vector3 CompensateOriginShift(Vector3 pos, Vector3 placedZeroLocal,
            Vector3 currentZeroLocal, bool coordReady)
            => coordReady ? pos + (currentZeroLocal - placedZeroLocal) : pos;

        internal static bool IsFreshRemotePose(bool hasLastRecvSample, bool waitingForFirstPose,
            int poseAppliedFrame, float nowUnscaled, float stateAt, float poseAppliedAt,
            float maxAgeSeconds, Vector3 pos)
        {
            if (!hasLastRecvSample || waitingForFirstPose || poseAppliedFrame < 0) return false;
            if (float.IsNaN(stateAt) || float.IsInfinity(stateAt) || stateAt < 0f) return false;
            if (float.IsNaN(poseAppliedAt) || float.IsInfinity(poseAppliedAt) || poseAppliedAt < 0f) return false;
            float recvAge = nowUnscaled - stateAt;
            float appliedAge = nowUnscaled - poseAppliedAt;
            if (recvAge < 0f || recvAge > maxAgeSeconds) return false;
            if (appliedAge < 0f || appliedAge > maxAgeSeconds) return false;
            return !float.IsNaN(pos.x) && !float.IsInfinity(pos.x) &&
                   !float.IsNaN(pos.y) && !float.IsInfinity(pos.y) &&
                   !float.IsNaN(pos.z) && !float.IsInfinity(pos.z);
        }

        /// <summary>
        /// Collects only resolved, recently applied remote avatar positions (matching
        /// <see cref="BoatAuthority"/>'s 5-second freshness window and compensating for
        /// floating-origin shifts via <c>PlacedZeroLocal</c>) so unresolved or stalled
        /// avatars cannot activate distant NPC boats.
        /// </summary>
        internal void CollectFreshRemotePositions(List<Vector3> into, float maxAgeSeconds = 5f)
        {
            if (into == null) return;
            float now = Time.unscaledTime;
            bool coordReady = CoordSpace.Ready;
            Vector3 zeroLocal = coordReady ? CoordSpace.RealToLocal(Vector3.zero) : Vector3.zero;
            foreach (var a in _remotes.Values)
            {
                if (a == null || a.Go == null) continue;
                Vector3 pos = CompensateOriginShift(a.Go.transform.position, a.PlacedZeroLocal, zeroLocal, coordReady);
                if (!IsFreshRemotePose(a.HasLastRecvSample, a.WaitingForFirstPose, a.PoseAppliedFrame,
                    now, a.StateAt, a.PoseAppliedAt, maxAgeSeconds, pos))
                    continue;
                into.Add(pos);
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
            if (CoopBehaviour.Instance?.AdminObservationActive == true) return TryGetObservationBodyOrigin(out worldPos);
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
            if (CoopBehaviour.Instance?.AdminObservationActive == true) return TryGetObservationBodyOrigin(out worldPos);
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

        public PlayerSync(NetClock clock)
            => _clock = clock ?? throw new System.ArgumentNullException(nameof(clock));

        private static bool CanSendLocalPose(DedicatedClientSession session)
        {
            // Do not consume the pose cadence during provisional Playing or
            // while the current WorldServer link is being replaced.
            return session != null && ReferenceEquals(CoopBehaviour.Instance?.Dedicated, session) &&
                SessionGateway.IsGameplayConnected();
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
            if (CoopBehaviour.Instance?.AdminObservationActive == true) return CoopBehaviour.Instance.AdminObservation.NativeCamera;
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

        internal bool IsRemoteAvatarPlaced(uint netId)
        {
            return _remotes.TryGetValue(netId, out RemoteAvatar a) && a.Go != null && !a.WaitingForFirstPose;
        }

        internal bool TryGetModPlayerInfo(uint netId, out Transform avatarRoot, out ushort aboardBoatIndex, out int renderLayer)
        {
            uint localNet = SessionGateway.LocalNetId();
            if (netId != 0u && netId == localNet)
            {
                avatarRoot = ResolveLocalPlayerBodyNow();
                int boatIdx = LocalBoatIndex;
                aboardBoatIndex = boatIdx >= 0 && boatIdx <= ushort.MaxValue &&
                                  SessionGateway.IsDedicatedKnownVessel((ushort)boatIdx)
                    ? (ushort)boatIdx
                    : BoatLocator.NoBoat;
                renderLayer = avatarRoot != null ? avatarRoot.gameObject.layer : 0;
                return avatarRoot != null;
            }
            if (_remotes.TryGetValue(netId, out RemoteAvatar a) && a.Go != null)
            {
                avatarRoot = a.Go.transform;
                aboardBoatIndex = a.HasPoseFrame && a.LastPoseFrame == CoordFrame.Boat
                    ? a.LastPoseBoatIndex
                    : BoatLocator.NoBoat;
                renderLayer = a.Go.layer;
                return true;
            }
            avatarRoot = null;
            aboardBoatIndex = BoatLocator.NoBoat;
            renderLayer = 0;
            return false;
        }
    }
}
