using System;
using System.Collections.Generic;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Replicates the host transform of each loaded embarkable boat, including dinghies.
    /// The <see cref="BoatLocator"/> index identifies the frame for players aboard and keeps
    /// the boat moving on guests even after they step ashore.
    /// </summary>
    public sealed class BoatSync
    {
        private sealed class HostBoat
        {
            public ushort Index;
            public uint NetId;
            public Transform Boat;
            public Rigidbody Rb;
            public Vector3 LastRealPos;
            public double LastRealTimeMs;
            public Vector3 LastSentPos;
            public Quaternion LastSentRot;
            public float LastSentTime;
            public float ActiveUntilTime;
            public bool HaveLast;
            public bool HaveSent;
            public BoatPauseSnapshot PauseSnapshot;
            public FrozenBodyWatch Frozen;
        }

        // Engaged can also mean a local freeze awaiting the next leader. Only actual
        // samples received from the current stream count towards shipyard readiness.
        private struct RemotePoseReadiness
        {
            private int _samples;
            private long _firstTick;
            internal bool Ready { get; private set; }

            internal void Receive(long tick)
            {
                if (_samples == 0) _firstTick = tick;
                if (_samples < SamplesBeforeEngage) _samples++;
            }

            internal void Placed(double renderTick)
            {
                if (_samples >= SamplesBeforeEngage && renderTick >= _firstTick) Ready = true;
            }
        }

        private sealed class ClientBoat
        {
            public ushort Index;
            public Transform Boat;
            public readonly VesselPoseStream Net = new VesselPoseStream();
            public readonly PlayerPlaybackClock Playback = new PlayerPlaybackClock();
            public RemotePoseReadiness RemotePose;
            public double RenderTick;
            /// <summary>The boat's body: on the hull itself or, as in game 0.39, on the hull's parent
            /// (the object with <c>BoatProbes</c> and <c>BoatDamage</c>). This is what is placed — the
            /// hull rides on it — so the body, its colliders and the hull never part.</summary>
            public Rigidbody Rb;
            /// <summary>False when another boat of this index set already drives the same body (two
            /// hulls under one root): only one owner places it and restores it.</summary>
            public bool OwnsBody;
            public bool PrevKinematic;
            public RigidbodyInterpolation PrevInterp;
            public Component PhysSwitcher;
            public bool PrevPaused;
            public bool PrevSwitcherEnabled;
            /// <summary>The host's motion, re-set on the kinematic body after every physics step: the
            /// game reads it for the wake, foam, hull sounds and apparent wind.</summary>
            public Vector3 Velocity;
            public Vector3 AngularVelocity;
            // Transfer in native body units, not presentation speed on the kinematic follower.
            public Vector3 PhysicalVelocity;
            public Vector3 PhysicalAngularVelocity;
            public double LastRotationTick;
            public Quaternion LastBodyRot;
            public bool HaveLastRot;
            public Vector3 LastRecvPos;
            public Quaternion LastRecvRot;
            public long LastRecvTick = long.MinValue;
            public bool HaveRecvPose;
            /// <summary>False while we are only buffering: physics is still vanilla and we apply nothing.</summary>
            public bool Engaged;
            public readonly WaveTimeline Waves = new WaveTimeline();
            public float LogicalY;
            public float VisualYOffset;
        }

        // Same capacity, ordering and duplicate-tick policy as NetTransform. An
        // underrun holds the last measured wave instead of predicting a new one.
        private sealed class WaveTimeline
        {
            private const int Capacity = 32;
            private struct SamplePoint
            {
                public long Tick;
                public float Y;
            }
            private readonly SamplePoint[] _samples = new SamplePoint[Capacity];
            private int _first, _count;

            public void Clear() => _first = _count = 0;

            public void Push(long tick, float y)
            {
                if (_count != 0 && tick < _samples[_first].Tick) return;
                int i = _count - 1;
                while (i >= 0 && _samples[(_first + i) % Capacity].Tick > tick) i--;
                if (i >= 0 && _samples[(_first + i) % Capacity].Tick == tick)
                {
                    _samples[(_first + i) % Capacity] = new SamplePoint { Tick = tick, Y = y };
                    return;
                }
                if (_count == Capacity)
                {
                    _first = (_first + 1) % Capacity;
                    _count--;
                    i--;
                }
                for (int j = _count; j > i + 1; j--)
                    _samples[(_first + j) % Capacity] = _samples[(_first + j - 1) % Capacity];
                _samples[(_first + i + 1) % Capacity] = new SamplePoint { Tick = tick, Y = y };
                _count++;
            }

            public float Sample(double tick)
            {
                if (_count == 0) return 0f;
                var next = _samples[(_first + _count - 1) % Capacity];
                if (tick >= next.Tick) return next.Y;
                for (int i = _count - 2; i >= 0; i--)
                {
                    var prev = _samples[(_first + i) % Capacity];
                    if (tick >= prev.Tick)
                        return Mathf.Lerp(prev.Y, next.Y, (float)((tick - prev.Tick) / ((double)next.Tick - prev.Tick)));
                    next = prev;
                }
                return next.Y;
            }
        }

        /// <summary>Snapshots to buffer before engaging slave mode. One sample can be arbitrarily stale
        /// (it is whatever arrived first), and acting on it means teleporting the deck to a pose the host
        /// has already left.</summary>
        private const int SamplesBeforeEngage = 2;

        private readonly NetClock _clock;
        private readonly NetRegistry _registry;
        private readonly Dictionary<ushort, HostBoat> _hostBoats = new Dictionary<ushort, HostBoat>();
        private readonly Dictionary<ushort, ClientBoat> _clientBoats = new Dictionary<ushort, ClientBoat>();
        private readonly NearGroupPlaybackClock _groupPlayback = new NearGroupPlaybackClock();
        private readonly List<NearGroupPlaybackClock.StreamSample> _groupSamples = new List<NearGroupPlaybackClock.StreamSample>(8);
        private bool _groupWasPaused;
        private int _groupAdvancedFrame = -1;
        private readonly HashSet<ushort> _refreshSeen = new HashSet<ushort>();
        private readonly List<ushort> _refreshRemove = new List<ushort>();

        private readonly HashSet<ushort> _warnedUnknown = new HashSet<ushort>();
        private float _sendTimer;
        private float _refreshTimer;
        private uint _firstBoatNetId;
        private bool _hasPublishedPauseSnapshots;
        private readonly BoatStateMsg _outboundMsg = new BoatStateMsg();
        private static Type _physSwitcherType;

        public float InterpDelayMs = 100f;
        public int SnapshotHz = 20;

        /// <summary>Supplies the player transform that may be REPOSITIONED so the first (potentially
        /// large) boat correction carries them instead of leaving them where the deck used to be. Must
        /// be the real player body — never the camera fallback. Set by the runtime layer.</summary>
        public Func<Transform> LocalPlayerProvider;

        /// <summary>Supplies the deck the local player is standing on right now (null = ashore/unknown).
        /// A null here means "don't touch the player" — never a licence to guess.</summary>
        public Func<Transform> LocalBoatProvider;

        /// <summary>Like <see cref="LocalBoatProvider"/> but forces a fresh resolve instead of reading a
        /// latch that a later step in the frame pipeline maintains. Preferred when it is set.</summary>
        public Func<Transform> ResolveLocalBoatProvider;

        /// <summary>True once at least one boat is actually driven by us (buffering alone doesn't count).</summary>
        public bool IsSlaving
        {
            get
            {
                foreach (var cb in _clientBoats.Values)
                    if (cb.Engaged) return true;
                return false;
            }
        }
        public uint BoatNetId => _firstBoatNetId;
        public int BoatCount => IsAuthoringAny ? _hostBoats.Count : _clientBoats.Count;

        internal void CopySimulatedBodies(List<Rigidbody> target)
        {
            if (target == null) return;
            target.Clear();
            if (!IsAuthoringAny || _hostBoats.Count == 0) return;
            foreach (var hb in _hostBoats.Values)
            {
                if (hb.Boat == null || !CanSimulateBoat(hb.Index)) continue;
                var rb = hb.Rb ?? (hb.Rb = FindBody(hb.Boat));
                if (rb == null) continue;
                bool dup = false;
                for (int i = 0; i < target.Count; i++)
                {
                    if (target[i] == rb) { dup = true; break; }
                }
                if (!dup) target.Add(rb);
            }
        }

        internal bool HasAnyUnsettledSimulatedBoat()
        {
            if (!IsAuthoringAny) return false;
            // Do not filter pending roster members through CanSimulateBoat: their lease is precisely
            // what prevents simulation, and some may not have a native hull yet (cold wakeup).
            if ((Auth as CoopSessionContext)?.HasPendingScopedVessel() == true) return true;
            foreach (var hb in _hostBoats.Values)
            {
                if (hb.Boat == null || !CanSimulateBoat(hb.Index)) continue;
                if (IsHandoverAwaitingSnapshot(hb.Index) || HoldsScopedNearBoat(hb.Index)) return true;
            }
            return false;
        }

        private IAuthorityContext Auth => Runtime.CoopBehaviour.Instance?.Authority;
        private bool IsAuthoringAny => Auth != null && Auth.HasBubbleAssignment && Auth.IsBubbleLeader;
        private bool CanSimulateBoat(ushort index) => Auth != null && Auth.HasBubbleAssignment && Auth.SimulatesBoat(index);
        public static bool IsHandoverAwaitingSnapshot(ushort boatIndex)
        {
            var ded = Runtime.CoopBehaviour.Instance?.Dedicated;
            if (ded == null) return false;
            return ded.PlayerMoveHoldsBoat(boatIndex) || (ded.Bubbles != null && ded.Bubbles.IsHandoverAwaitingSnapshot(boatIndex)) ||
                   (ded.Handovers != null && ded.Handovers.IsHandoverAwaitingSnapshot(boatIndex));
        }
        private bool ShouldSlaveBoat(ushort index) => Auth != null && Auth.HasBubbleAssignment && Auth.DrivesRemoteBoat(index);
        private bool HoldsScopedNearBoat(ushort index) => (Auth as CoopSessionContext)?.IsScopedLeasePending(index) == true || Runtime.CoopBehaviour.Instance?.Dedicated?.PlayerMoveHoldsBoat(index)==true;
        private bool SessionConnected => SessionGateway.IsDedicatedActive && SessionGateway.IsDedicatedPlaying;

        private void EmitBoatState(BoatStateMsg msg, LiteNetLib.DeliveryMethod method)
        {
            var ded = Runtime.CoopBehaviour.Instance?.Dedicated;
            if (ded != null && ded.IsConnected)
                ded.Send(msg, method);
        }

        public BoatSync(NetClock clock, NetRegistry registry)
        {
            _clock = clock ?? throw new ArgumentNullException(nameof(clock));
            _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        }

        // Host: author all embarkable boats

        /// <summary>No boat moves this fast (m/s); a sample-to-sample speed above it is a teleport.</summary>
        private const float TeleportSpeed = 200f;

        // Sample the sender's own clock, independently of server calendar/EnvState arrival order.
        internal static float CaptureMotionRate()
        {
            if (Runtime.CoopBehaviour.Instance?.HostPause?.Frozen == true) return 0f;
            return WorldClockRates.CaptureMotionRate(Time.timeScale, Time.deltaTime, Time.unscaledDeltaTime);
        }

        private static Vector3 NativeBodyVelocity(Rigidbody rb)
            => rb != null && !rb.isKinematic && BoatAuthority.Finite(rb.velocity) ? rb.velocity : Vector3.zero;
        private const int ActiveSnapshotHz = 30;
        private const float IdleKeepaliveSec = 0.5f;
        private const float ActiveTailSec = 1.5f;
        private const float IdlePosEpsilon = 0.02f;
        private const float IdleRotEpsilonDeg = 0.15f;
        private const float ActiveCrewRadius = 250f;

        private bool FlushPausedBoats()
        {
            var auth = Auth;
            uint bubbleId = auth?.ActiveBubbleId ?? 0u;
            uint bubbleEpoch = auth?.ActiveBubbleEpoch ?? 0u;
            bool sent = false;
            foreach (var hb in _hostBoats.Values)
            {
                bool eligible = hb.Boat != null && CanSimulateBoat(hb.Index) &&
                                !IsHandoverAwaitingSnapshot(hb.Index) && !ShipyardSync.Suspended(hb.Index);
                if (!hb.PauseSnapshot.ShouldSend(eligible, bubbleId, bubbleEpoch)) continue;

                if (hb.Rb == null) hb.Rb = FindBody(hb.Boat);
                Vector3 pauseReal = LogicalRealPosition(hb.Boat, hb.Rb);
                Quaternion pauseRot = hb.Boat.rotation;
                _outboundMsg.NetId = hb.NetId;
                _outboundMsg.BoatIndex = hb.Index;
                _outboundMsg.Tick = _clock.ServerTick;
                _outboundMsg.RealPos = pauseReal;
                _outboundMsg.Rot = pauseRot;
                _outboundMsg.RealVel = NativeBodyVelocity(hb.Rb);
                _outboundMsg.MotionRate = 0f;
                _outboundMsg.SimWaveYmm = BoatStateMsg.EncodeSimWaveY(OceanSurfaceEvaluator.GetLastSimWaveY(hb.Index));
                EmitBoatState(_outboundMsg, LiteNetLib.DeliveryMethod.ReliableOrdered);
                hb.PauseSnapshot.MarkSent(bubbleId, bubbleEpoch);
                _hasPublishedPauseSnapshots = sent = true;

                hb.LastRealPos = pauseReal;
                hb.LastRealTimeMs = _clock.LocalTimeMs;
                hb.HaveLast = true;
                hb.LastSentPos = pauseReal;
                hb.LastSentRot = pauseRot;
                hb.LastSentTime = Time.unscaledTime;
                hb.HaveSent = true;
            }
            return sent;
        }

        private void ClearPublishedPauseSnapshots()
        {
            if (!_hasPublishedPauseSnapshots) return;
            foreach (var hb in _hostBoats.Values)
                hb.PauseSnapshot = default;
            _hasPublishedPauseSnapshots = false;
        }

        public void Tick(float dt)
        {
            if (!IsAuthoringAny || !SessionConnected || !CoordSpace.Ready || !InWorld())
            {
                ClearPublishedPauseSnapshots();
                return;
            }

            var coop = Runtime.CoopBehaviour.Instance;
            bool paused = coop?.Pause?.Active == true || coop?.HostPause?.Frozen == true;
            // Keep discovery ticking during a manual pause: a just-loaded/rebound hull still
            // needs an initial stationary pose even though scaled time is stopped.
            RefreshHostBoats(paused ? Time.unscaledDeltaTime : dt);
            if (!paused) ClearPublishedPauseSnapshots();
            if (_hostBoats.Count == 0) return;

            // Do not overwrite a reliable stop with a normal motion sample. A teleport uses
            // subsequent unscaled ticks to keep its stationary interpolation buffer fed.
            if (paused && (FlushPausedBoats() || coop?.Pause?.Settling != true)) return;

            // Default 20 Hz config upgrades active boats to 30 Hz; an explicit custom config value is respected.
            int activeHz = SnapshotHz == 20 ? ActiveSnapshotHz : Mathf.Max(1, SnapshotHz);
            float interval = 1f / activeHz;
            _sendTimer += dt;
            if (_sendTimer < interval) return;
            _sendTimer %= interval;

            long tick = _clock.ServerTick;
            double nowMs = _clock.LocalTimeMs;
            float unscaledNow = Time.unscaledTime;
            float motionRate = paused ? 0f : CaptureMotionRate();
            Transform hostBoat = LocalBoatProvider != null ? LocalBoatProvider() : null;
            Transform hostPlayer = LocalPlayerProvider != null ? LocalPlayerProvider() : null;

            foreach (var hb in _hostBoats.Values)
            {
                if (!CanSimulateBoat(hb.Index) || IsHandoverAwaitingSnapshot(hb.Index) || hb.Boat == null || ShipyardSync.Suspended(hb.Index))
                {
                    hb.HaveLast = hb.HaveSent = false;
                    hb.Frozen = default;
                    continue;
                }

                if (hb.Rb == null) hb.Rb = FindBody(hb.Boat);
                if (!paused) ReportFrozenBody(hb, unscaledNow);
                Vector3 real = LogicalRealPosition(hb.Boat, hb.Rb);
                Quaternion rot = hb.Boat.rotation;
                Vector3 diffVel = Vector3.zero;
                bool teleport = false;
                // Scale teleport guard with Time.timeScale so fast vessels sailing at 16x-24x are not treated as teleports.
                float teleportLimit = TeleportSpeed * Mathf.Max(1f, Time.timeScale);
                float teleportLimitSq = teleportLimit * teleportLimit;
                if (hb.HaveLast)
                {
                    float secs = (float)((nowMs - hb.LastRealTimeMs) * 0.001);
                    if (secs > 0.0001f) diffVel = (real - hb.LastRealPos) / secs;
                    // A teleport, not motion: a client that runs past this sample would
                    // extrapolate the boat by the whole jump.
                    if (diffVel.sqrMagnitude > teleportLimitSq)
                    {
                        diffVel = Vector3.zero;
                        teleport = true;
                    }
                }
                hb.LastRealPos = real;
                hb.LastRealTimeMs = nowMs;
                hb.HaveLast = true;

                // Native linear velocity is never multiplied by world/sleep scale for transfer.
                // Keep the displacement fallback only for visual/native motion without a usable Rigidbody.
                Vector3 nativeVel = !paused && !teleport && motionRate >= 0.01f ? diffVel / motionRate : Vector3.zero;
                if (!teleport && hb.Rb != null && !hb.Rb.isKinematic)
                {
                    Vector3 native = NativeBodyVelocity(hb.Rb);
                    Vector3 wall = native * motionRate;
                    if (wall.sqrMagnitude <= teleportLimitSq)
                        nativeVel = native;
                }

                bool moving = !hb.HaveSent || teleport ||
                    (nativeVel * motionRate).sqrMagnitude > 0.0025f ||
                    (real - hb.LastSentPos).sqrMagnitude > IdlePosEpsilon * IdlePosEpsilon ||
                    Quaternion.Angle(rot, hb.LastSentRot) > IdleRotEpsilonDeg;
                bool crewed = (hostBoat != null && (hostBoat == hb.Boat || hostBoat.IsChildOf(hb.Boat))) ||
                    (hostPlayer != null && (hostPlayer.position - hb.Boat.position).sqrMagnitude <= ActiveCrewRadius * ActiveCrewRadius) ||
                    (BoatAuthority.Instance != null && BoatAuthority.Instance.AnyActorNear(hb.Boat, ActiveCrewRadius));
                if (crewed || moving)
                    hb.ActiveUntilTime = unscaledNow + ActiveTailSec;

                if (unscaledNow > hb.ActiveUntilTime && unscaledNow - hb.LastSentTime < IdleKeepaliveSec)
                    continue;

                hb.LastSentPos = real;
                hb.LastSentRot = rot;
                hb.LastSentTime = unscaledNow;
                hb.HaveSent = true;

                _outboundMsg.NetId = hb.NetId;
                _outboundMsg.BoatIndex = hb.Index;
                _outboundMsg.Tick = tick;
                _outboundMsg.RealPos = real;
                _outboundMsg.Rot = rot;
                _outboundMsg.RealVel = nativeVel;
                _outboundMsg.MotionRate = motionRate;
                _outboundMsg.SimWaveYmm = BoatStateMsg.EncodeSimWaveY(OceanSurfaceEvaluator.GetLastSimWaveY(hb.Index));
                EmitBoatState(_outboundMsg, LiteNetLib.DeliveryMethod.Unreliable);
            }
        }

        private static void ReportFrozenBody(HostBoat hb, float now)
        {
            if (hb.Rb == null) return;
            bool dock = MooringSync.HoldsDockBody(hb.Rb), frozen = hb.Rb.isKinematic;
            var horizon = frozen ? HullHorizon.Of(hb.Rb) : null;
            // The game itself stops every other ship while the player sleeps, and the player's own one in a shipyard.
            // That time proves nothing: it neither starts a freeze nor ends one.
            if (horizon != null && (GameState.currentBoat == horizon.transform ? (bool)GameState.currentShipyard : GameState.sleeping)) return;
            if (!hb.Frozen.Observe(frozen, now, dock ? FrozenBodyWatch.DockLimit : FrozenBodyWatch.Limit, out bool ended, out float seconds)) return;
            string boat = "[BoatSync] Boat #" + hb.Index;
            if (ended)
            {
                Plugin.Logger.LogInfo(boat + " moves again after " + seconds.ToString("0.0") + " s without physics.");
                return;
            }
            var items = hb.Rb.GetComponent<BoatLocalItems>();
            Plugin.Logger.LogWarning(boat + " is simulated here, but its physics has been off for " + seconds.ToString("0.0") +
                " s: hold=" + VesselBodyHoldTable.Instance.GetOwner(hb.Rb) + " dock=" + dock + " recovering=" + GameState.recovering +
                " itemsReady=" + (items == null || items.SafeToEnableBoatPhysics()) + " close=" + (horizon != null ? horizon.closeToPlayer.ToString() : "?"));
        }

        // Client: receive/apply boat poses

        public void OnBoatState(BoatStateMsg msg, LiteNetLib.NetPeer fromPeer)
        {
            // A pending local lease owns a kinematic hold, not a follower stream.
            // A pose already relayed before reassignment can still arrive here.
            if (HoldsScopedNearBoat(msg.BoatIndex) || !ShouldSlaveBoat(msg.BoatIndex)) return;
            // The main menu shares the world scene; don't slave boats before the host's save is loaded.
            if (!InWorld()) return;

            Transform boat = BoatLocator.FindByIndex(msg.BoatIndex, out bool unowned);
            // FindByIndex resolves unowned saveable hulls too. Ownership release must survive
            // late datagrams from the old stream; a later purchase will admit fresh poses again.
            if (unowned) return;
            if (boat == null)
            {
                if (!_warnedUnknown.Contains(msg.BoatIndex) && BoatLocator.IndicesAuthoritative)
                {
                    _warnedUnknown.Add(msg.BoatIndex);
                    Plugin.Logger.LogWarning("[BoatSync] Host streams boat #" + msg.BoatIndex +
                                             " (sceneIndex " + BoatLocator.SceneIndexOf(msg.BoatIndex) +
                                             ") but this world has no such boat - worlds differ?");
                }
                return;
            }

            var cb = EnsureClientBoat(msg.BoatIndex, msg.NetId, boat);
            double localNow = _clock.LocalTimeMs;
            double serverNow = localNow + _clock.OffsetMs;
            if (!cb.HaveRecvPose || msg.Tick > cb.LastRecvTick)
            {
                cb.RemotePose.Receive(msg.Tick);
                long tickGap = cb.HaveRecvPose ? msg.Tick - cb.LastRecvTick : 0L;
                bool stationaryKeepalive = cb.HaveRecvPose && (
                    ((msg.RealVel * msg.MotionRate).sqrMagnitude <= 0.0025f &&
                     (msg.RealPos - cb.LastRecvPos).sqrMagnitude <= IdlePosEpsilon * IdlePosEpsilon &&
                     Quaternion.Angle(msg.Rot, cb.LastRecvRot) <= IdleRotEpsilonDeg) ||
                    (tickGap >= 400L &&
                     (msg.RealVel * msg.MotionRate).sqrMagnitude < 0.04f &&
                     (msg.RealPos - cb.LastRecvPos).sqrMagnitude < 1f &&
                     Quaternion.Angle(msg.Rot, cb.LastRecvRot) < 15f));
                cb.LastRecvPos = msg.RealPos;
                cb.LastRecvRot = msg.Rot;
                cb.LastRecvTick = msg.Tick;
                cb.HaveRecvPose = true;

                if (stationaryKeepalive)
                    cb.Playback.ObserveIdle(msg.Tick, serverNow, localNow);
                else
                    cb.Playback.Observe(msg.Tick, serverNow, localNow);
            }
            cb.Net.Push(msg.Tick, msg.RealPos, msg.Rot, msg.RealVel, msg.MotionRate);
            cb.Waves.Push(msg.Tick, BoatStateMsg.DecodeSimWaveY(msg.SimWaveYmm));
        }

        internal static bool IsWorldPauseFrozen(HostPauseSync hostPause) =>
            hostPause?.Frozen == true &&
            (!hostPause.HasState || (hostPause.Reasons & ~WorldPauseReason.Settling) != WorldPauseReason.None);

        internal static bool IsPlaybackFrozen(HostPauseSync hostPause) =>
            IsWorldPauseFrozen(hostPause) || Time.timeScale <= 0.0001f;

        public void ApplyRemote()
        {
            if (!SessionConnected) return;
            if (!CoordSpace.Ready) return;
            var hostPause = Runtime.CoopBehaviour.Instance?.HostPause;
            bool worldFrozen = IsWorldPauseFrozen(hostPause);
            bool localPaused = Time.timeScale <= 0.0001f && !worldFrozen;
            if (worldFrozen || localPaused)
                _groupWasPaused = true;
            if (_clientBoats.Count == 0) return;
            Transform localBoat = ResolveLocalBoatProvider != null ? ResolveLocalBoatProvider() : LocalBoatProvider?.Invoke();
            // The player can board while playback is paused or a takeover is pinned.
            if (localBoat != null)
                foreach (var cb in _clientBoats.Values)
                    if (cb.VisualYOffset != 0f && IsLocalBody(cb, localBoat)) RestoreLogicalY(cb);
            if (worldFrozen)
            {
                foreach (var cb in _clientBoats.Values)
                {
                    if (!ShouldSlaveBoat(cb.Index) || cb.Boat == null || !cb.Engaged || ShipyardSync.Suspended(cb.Index)) continue;
                    if (HoldsScopedNearBoat(cb.Index)) PinScopedNearBody(cb);
                    // Pause stops presentation, not the native velocity of the rendered pose.
                    cb.Velocity = Vector3.zero;
                    cb.AngularVelocity = Vector3.zero;
                    SetMotion(cb);
                }
                return;
            }
            if (localPaused)
                return;

            double localNow = _clock.LocalTimeMs;
            double serverNow = localNow + _clock.OffsetMs;
            if (_groupWasPaused)
            {
                _groupPlayback.OnPauseResume(localNow);
                _groupWasPaused = false;
            }

            // Choose one shared presentation tick R for all active near slaved boats in this bubble
            // so hulls, deck attachments and the Crest ocean surface render at the same simulation instant.
            _groupSamples.Clear();
            foreach (var cb in _clientBoats.Values)
            {
                if (!ShouldSlaveBoat(cb.Index) || cb.Boat == null || ShipyardSync.Suspended(cb.Index) ||
                    HoldsScopedNearBoat(cb.Index) || !cb.Net.HasData || !cb.Playback.HasSample)
                    continue;
                bool isFresh = (localNow - cb.Playback.LastArrivalMs) < NearGroupPlaybackClock.StreamFreshnessLimitMs;
                _groupSamples.Add(new NearGroupPlaybackClock.StreamSample
                {
                    IsLocal = localBoat != null && IsLocalBody(cb, localBoat),
                    IsFresh = isFresh,
                    IsIdle = cb.Playback.IsIdle,
                    DelayMs = cb.Playback.EffectiveDelayMs(InterpDelayMs),
                });
            }
            double sharedRenderTick = _groupPlayback.Advance(serverNow, localNow, InterpDelayMs, _groupSamples);
            _groupAdvancedFrame = Time.frameCount;

            foreach (var cb in _clientBoats.Values)
            {
                if (!ShouldSlaveBoat(cb.Index) || cb.Boat == null || ShipyardSync.Suspended(cb.Index)) continue;
                if (HoldsScopedNearBoat(cb.Index))
                {
                    PinScopedNearBody(cb);
                    continue;
                }
                if (!cb.Net.HasData) continue;
                cb.RenderTick = sharedRenderTick;

                // Not slaved yet: keep buffering under vanilla physics until the stream is trustworthy,
                // then take over in one controlled step (see EngageSlave).
                if (!cb.Engaged)
                {
                    if (cb.Net.SampleCount < SamplesBeforeEngage) continue;
                    EngageSlave(cb);
                    continue;   // EngageSlave already applied this frame's pose
                }

                Place(cb, localBoat);
            }
        }

        internal double SharedRenderDelayMs => _groupPlayback.TargetDelayMs;
        internal int SharedRenderActiveStreams => _groupPlayback.ActiveStreamCount;
        internal int SharedRenderExcludedStreams => _groupPlayback.ExcludedStreamCount;

        internal void ResetGroupPlayback()
        {
            _groupPlayback.Reset(preservePosition: false);
            _groupWasPaused = false;
            _groupAdvancedFrame = -1;
        }

        internal bool TryGetFollowerRenderTick(double serverNow, double localNow, bool frozen, out double renderTick)
        {
            bool paused = frozen || Time.timeScale <= 0.0001f;
            if (paused)
            {
                _groupWasPaused = true;
                if (_groupPlayback.HasRenderTick)
                {
                    renderTick = _groupPlayback.RenderTick;
                    return true;
                }
                renderTick = serverNow - InterpDelayMs;
                return false;
            }
            if (_groupPlayback.HasRenderTick && _groupAdvancedFrame == Time.frameCount)
            {
                renderTick = _groupPlayback.RenderTick;
                return true;
            }
            if (_groupWasPaused)
            {
                _groupPlayback.OnPauseResume(localNow);
                _groupWasPaused = false;
            }
            _groupSamples.Clear();
            renderTick = _groupPlayback.Advance(serverNow, localNow, InterpDelayMs, _groupSamples);
            _groupAdvancedFrame = Time.frameCount;
            return true;
        }

        private static void PinScopedNearBody(ClientBoat cb)
        {
            // No transform or interpolation-buffer writes: preserve the body
            // staged by the canonical snapshot until its exact grant arrives.
            var body = cb.Rb;
            if (!cb.Engaged || !cb.OwnsBody || body == null || cb.Boat == null || FindBody(cb.Boat) != body) return;
            if (!body.isKinematic) body.isKinematic = true;
            if (body.interpolation != RigidbodyInterpolation.None) body.interpolation = RigidbodyInterpolation.None;
            if (cb.PhysSwitcher is Behaviour switcher && switcher != null && switcher.enabled)
                switcher.enabled = false;
        }

        internal struct WaterMarker
        {
            public ushort Boat;
            public bool Local;
            public double RenderTick, LatestTick;
            public Vector3 Real;
            public float Offset, SimWave, Roll, VelocityY, WaterLevel;
        }

        internal bool TryWaterMarker(ushort index, Transform local, double serverNow, out WaterMarker marker)
        {
            marker = default;
            Transform hull;
            Rigidbody body;
            if (CanSimulateBoat(index) && _hostBoats.TryGetValue(index, out var host))
            {
                hull = host.Boat;
                body = host.Rb;
                marker.RenderTick = serverNow;
                marker.LatestTick = double.NaN;
                marker.SimWave = OceanSurfaceEvaluator.GetLastSimWaveY(index);
            }
            else if (ShouldSlaveBoat(index) && !HoldsScopedNearBoat(index) &&
                     _clientBoats.TryGetValue(index, out var remote) && remote.Engaged &&
                     remote.HaveRecvPose && remote.RemotePose.Ready)
            {
                hull = remote.Boat;
                body = remote.Rb;
                marker.RenderTick = remote.RenderTick;
                marker.LatestTick = remote.LastRecvTick;
                marker.SimWave = remote.Waves.Sample(remote.RenderTick);
            }
            else return false;
            if (hull == null || ShipyardSync.Suspended(index)) return false;
            marker.Boat = index;
            marker.Local = local != null && (local == hull || (body != null && local.IsChildOf(body.transform)));
            marker.Real = CoordSpace.LocalToReal(hull.position);
            marker.Offset = marker.Real.y - LogicalRealPosition(hull, body).y;
            marker.Roll = Mathf.DeltaAngle(0f, hull.eulerAngles.z);
            marker.VelocityY = body != null ? body.velocity.y : float.NaN;
            var damage = hull.GetComponentInParent<BoatDamage>();
            marker.WaterLevel = damage != null ? damage.waterLevel : float.NaN;
            return true;
        }

        internal bool TryGetRenderTick(ushort boat, out double tick)
        {
            if (_clientBoats.TryGetValue(boat, out var cb) && cb.Engaged && cb.Boat != null)
            { tick = cb.RenderTick; return true; }
            tick = 0;
            return false;
        }

        internal bool TryGetRenderTick(ushort boat, out long tick)
        {
            if (TryGetRenderTick(boat, out double exact))
            { tick = (long)Math.Floor(exact); return true; }
            tick = 0;
            return false;
        }

        /// <summary>
        /// Put the boat where the host's stream says its hull is. The stream carries the HULL's pose,
        /// but the body may sit on the hull's parent (game 0.39), so the body is placed such that the
        /// hull lands on that pose, using the hull's current offset inside the body — the hull, its
        /// colliders and the body stay one rigid object, on the host's place.
        /// </summary>
        private void Place(ClientBoat cb, Transform localBoat)
        {
            if (!cb.Net.SampleAt(cb.RenderTick, out Vector3 hullPos, out Quaternion hullRot, out Vector3 vel,
                out Vector3 physicalVelocity, out float sampledRate))
                return;

            if (cb.Rb == null)
            {
                cb.Boat.SetPositionAndRotation(hullPos, hullRot);
                cb.RemotePose.Placed(cb.RenderTick);
                return;
            }
            if (!TryClaimBody(cb)) return;

            // Kinematic and not interpolated while we drive the transform directly. With
            // RigidbodyInterpolation.Interpolate the rendered pose is blended between FIXED-step
            // physics poses, not the one written this Update, so it oscillates against our writes
            // with an error proportional to boat velocity — seen as the player/camera bobbing
            // vertically in time with the swell. BoatPhysicsSwitcher re-enables Interpolate every
            // LateUpdate (we disable that component while slaved) and the shipyard sets the body's
            // kinematic flag on its own; BoatHorizon.UpdateKinematic is skipped for a driven body
            // (NpcBoatPatches). This is the belt-and-braces for all three.
            if (!cb.Rb.isKinematic) cb.Rb.isKinematic = true;
            if (cb.Rb.interpolation != RigidbodyInterpolation.None)
                cb.Rb.interpolation = RigidbodyInterpolation.None;

            Transform body = cb.Rb.transform;
            TryCacheHullInBody(cb.Index, cb.Boat, body);
            Vector3 hullOffset = Quaternion.Inverse(body.rotation) * (cb.Boat.position - body.position);
            Quaternion hullInBody = Quaternion.Inverse(body.rotation) * cb.Boat.rotation;
            Quaternion bodyRot = hullRot * Quaternion.Inverse(hullInBody);
            Vector3 bodyPos = hullPos - bodyRot * hullOffset;
            bool isLocalBoat = IsLocalBody(cb, localBoat);
            cb.LogicalY = bodyPos.y;
            float targetOffset = OceanSurfaceEvaluator.ComputeVisualYOffset(bodyPos, cb.Waves.Sample(cb.RenderTick), isLocalBoat);
            float dtVis = Time.deltaTime;
            cb.VisualYOffset = !isLocalBoat && dtVis > 0f
                ? Mathf.Lerp(cb.VisualYOffset, targetOffset, 1f - Mathf.Exp(-10f * dtVis))
                : targetOffset;
            bodyPos.y += cb.VisualYOffset;
            body.SetPositionAndRotation(bodyPos, bodyRot);
            cb.RemotePose.Placed(cb.RenderTick);

            // RealVel is per second of the host's clock (real time); a body's velocity is per second of
            // local game time. The host can warp its clock during shared sleep while ours stays normal.
            float localScale = Mathf.Max(Time.timeScale, 0.0001f);
            cb.Velocity = vel / localScale;
            cb.PhysicalVelocity = physicalVelocity;
            cb.AngularVelocity = AngularVelocity(cb, bodyRot, sampledRate);
            // Keep presentation motion. Hand the turn to physics only if its entire measured
            // interval had a known rate; the local scaled frame duration is not the source clock.
            cb.PhysicalAngularVelocity = cb.AngularVelocity.sqrMagnitude > 0f
                ? cb.AngularVelocity * cb.Net.AngularHandoffScale(cb.LastRotationTick, cb.RenderTick, sampledRate, localScale)
                : Vector3.zero;
            cb.LastRotationTick = cb.RenderTick;
            SetMotion(cb);
        }

        /// <summary>A rotation step faster than this (rad/s) is a teleport, not a turn.</summary>
        private const float MaxAngularSpeed = 10f;

        private static Vector3 AngularVelocity(ClientBoat cb, Quaternion bodyRot, float sampledRate)
        {
            Vector3 w = Vector3.zero;
            float dt = Time.deltaTime;
            if (cb.HaveLastRot && dt > 0.0001f)
            {
                Quaternion delta = bodyRot * Quaternion.Inverse(cb.LastBodyRot);
                if (delta.w < 0f)
                {
                    delta.x = -delta.x;
                    delta.y = -delta.y;
                    delta.z = -delta.z;
                    delta.w = -delta.w;
                }
                delta.ToAngleAxis(out float degrees, out Vector3 axis);
                if (degrees > 180f) degrees -= 360f;
                w = axis * (degrees * Mathf.Deg2Rad / dt);
                float maxAng = MaxAngularSpeed * Mathf.Max(1f, sampledRate);
                if (float.IsNaN(w.x) || float.IsInfinity(w.x) || w.sqrMagnitude > maxAng * maxAng)
                    w = Vector3.zero;
            }
            cb.LastBodyRot = bodyRot;
            cb.HaveLastRot = true;
            return w;
        }

        /// <summary>A kinematic body reports zero velocity after every physics step, and a velocity set
        /// on it moves nothing (checked in game 0.39). It is set again after each step, so every
        /// reader in FixedUpdate, Update and LateUpdate sees the host's motion.</summary>
        private void SetMotion(ClientBoat cb)
        {
            if (cb.Rb == null || !cb.OwnsBody || !cb.Rb.isKinematic ||
                !VesselBodyHoldTable.Instance.IsHeldBy(cb.Rb, BodyHoldOwner.Slaved) ||
                HoldsScopedNearBoat(cb.Index)) return;
            cb.Rb.velocity = cb.Velocity;
            cb.Rb.angularVelocity = cb.AngularVelocity;
        }

        /// <summary>Client: called after every physics step (<c>WaitForFixedUpdate</c>).</summary>
        public void AfterPhysicsStep()
        {
            if (!SessionConnected) return;
            bool paused = Runtime.CoopBehaviour.Instance?.HostPause?.Frozen == true;
            foreach (var cb in _clientBoats.Values)
            {
                if (!cb.Engaged || !ShouldSlaveBoat(cb.Index) || cb.Boat == null || ShipyardSync.Suspended(cb.Index)) continue;
                if (paused)
                {
                    // Pause stops presentation, not the native velocity of the rendered pose.
                    cb.Velocity = Vector3.zero;
                    cb.AngularVelocity = Vector3.zero;
                }
                SetMotion(cb);
            }
        }

        /// <summary>Hits and water over the side that <see cref="BoatDamagePatches"/> kept from a
        /// client's copy of a boat in this session.</summary>
        public static int IgnoredImpacts, IgnoredOverflows;

        /// <summary>Client: is <paramref name="boatRoot"/> (the object with <c>BoatDamage</c>) the
        /// root of a hull placed from the host's stream.</summary>
        public bool Drives(Transform boatRoot)
        {
            if (boatRoot == null) return false;
            foreach (var cb in _clientBoats.Values)
                if (cb.Engaged && cb.Boat != null && cb.Boat.IsChildOf(boatRoot)) return true;
            return false;
        }

        /// <summary>Client: is <paramref name="body"/> a boat body placed from the host's stream. Its
        /// kinematic flag is ours, not <c>BoatHorizon</c>'s.</summary>
        public bool DrivesBody(Rigidbody body)
        {
            if (body == null) return false;
            foreach (var cb in _clientBoats.Values)
                if (cb.Engaged && cb.Rb == body) return true;
            return false;
        }

        // A leader never appears in DrivesBody. A stale host registry entry alone
        // must not prevent a sold hull from returning to the showroom.
        internal bool HasVesselAuthority(ushort index) =>
            CanSimulateBoat(index) || ShouldSlaveBoat(index) || HoldsScopedNearBoat(index);

        /// <summary>One line per placed boat for the debug panel.</summary>
        public void DescribeClientBoats(List<string> lines)
        {
            foreach (var cb in _clientBoats.Values)
            {
                if (!cb.Engaged || cb.Boat == null) continue;
                string line = "#" + cb.Index + " " + cb.Boat.name + ": ";
                if (cb.Rb == null) line += "no body, hull placed";
                else
                    line += (cb.Rb.transform == cb.Boat ? "hull" : "root '" + cb.Rb.name + "'") +
                            (cb.OwnsBody ? "" : " (driven by another hull)") + ", " +
                            (cb.Rb.isKinematic ? "kinematic" : "dynamic") + ", interp " + cb.Rb.interpolation +
                            ", speed " + cb.Rb.velocity.magnitude.ToString("F1") + " m/s";
                lines.Add(line);
            }
        }

        private static bool InWorld()
        {
            try { return GameState.playing && !GameState.currentlyLoading; }
            catch { return false; }
        }

        public Transform GetBoatByIndex(ushort index)
        {
            if (DynamicBoatCloneManager.IsExpectedClone(index)) return BoatLocator.FindByIndex(index);
            if (ShouldSlaveBoat(index) && _clientBoats.TryGetValue(index, out var cb) && cb.Boat != null)
                return cb.Boat;
            if (IsAuthoringAny && _hostBoats.TryGetValue(index, out var hb) && hb.Boat != null)
                return hb.Boat;
            return BoatLocator.FindByIndex(index);
        }

        // Host boat discovery

        private void RefreshHostBoats(float dt)
        {
            _refreshTimer += dt;
            if (_refreshTimer < 1f && _hostBoats.Count > 0) return;
            _refreshTimer = 0f;

            // Includes boats hidden for distance: their pose is still valid.
            var boats = BoatLocator.FindBoats();
            if (!BoatLocator.IndicesAuthoritative && _hostBoats.Count == 0) return;

            _refreshSeen.Clear();
            for (int i = 0; i < boats.Count; i++)
            {
                var boat = boats[i];
                if (boat == null) continue;
                ushort idx = BoatLocator.IndexOf(boat);
                if (idx == BoatLocator.NoBoat) continue;
                _refreshSeen.Add(idx);

                if (!_hostBoats.TryGetValue(idx, out var hb))
                {
                    hb = new HostBoat
                    {
                        Index = idx,
                        NetId = _registry.AllocateId(),
                        Boat = boat,
                    };
                    _hostBoats[idx] = hb;
                    _registry.Register(hb.NetId, NetObjKind.Boat, NetRegistry.HostAuthority, boat);
                    if (_firstBoatNetId == 0) _firstBoatNetId = hb.NetId;
                    Plugin.Logger.LogInfo("[BoatSync] Boat #" + idx + " registered NetId=" + hb.NetId +
                                          " ('" + BoatLocator.PathOf(boat) + "')");
                }
                else if (hb.Boat != boat)
                {
                    hb.Boat = boat;
                    hb.Rb = null;
                    hb.PauseSnapshot = default;
                    hb.HaveLast = hb.HaveSent = false;
                    _registry.Register(hb.NetId, NetObjKind.Boat, NetRegistry.HostAuthority, boat);
                    Plugin.Logger.LogInfo("[BoatSync] Boat #" + idx + " rebound ('" + BoatLocator.PathOf(boat) + "')");
                }
            }

            _refreshRemove.Clear();
            foreach (var kv in _hostBoats)
                if (!_refreshSeen.Contains(kv.Key)) _refreshRemove.Add(kv.Key);
            for (int i = 0; i < _refreshRemove.Count; i++)
            {
                ushort idx = _refreshRemove[i];
                _registry.Remove(_hostBoats[idx].NetId);
                _hostBoats.Remove(idx);
            }
            _refreshSeen.Clear();
            _refreshRemove.Clear();
        }

        // Client slave / restore

        public void RefreshOwnedBoats()
        {
            if (!IsAuthoringAny) return;
            BoatLocator.Invalidate();
            _refreshTimer = 1f;
            RefreshHostBoats(0f);
        }

        private ClientBoat EnsureClientBoat(ushort index, uint netId, Transform boat)
        {
            if (_clientBoats.TryGetValue(index, out var cb))
            {
                if (cb.Boat == boat) return cb;
                RestoreClientBoat(cb);
                _clientBoats.Remove(index);
            }

            // Physics is deliberately left vanilla here — we only start buffering. Taking authority is
            // deferred to EngageSlave once the stream is worth acting on.
            cb = new ClientBoat { Index = index, Boat = boat };
            _clientBoats[index] = cb;
            _registry.Register(netId, NetObjKind.Boat, NetRegistry.HostAuthority, boat);
            if (_firstBoatNetId == 0) _firstBoatNetId = netId;

            Plugin.Logger.LogInfo("[BoatSync] Client boat #" + index + " tracked: NetId=" + netId +
                                  " ('" + BoatLocator.PathOf(boat) + "'), buffering before slave mode");
            return cb;
        }

        /// <summary>
        /// Take authority over a client boat and perform the FIRST correction as one controlled step.
        ///
        /// This is the frame that used to drop guests through the deck on join. The client's freshly
        /// loaded boat sits wherever its save put it, the host's is somewhere else entirely, and the
        /// first <see cref="NetTransform.Apply"/> closes that gap in a single frame. Two things go
        /// wrong with a naive teleport: anything standing on the deck but not parented to it is left
        /// behind, and a direct transform write on a kinematic rigidbody does not refresh the collider's
        /// pose in PhysX until the next physics step — so for one frame the deck's collision geometry is
        /// still at the old place and a character controller falls straight through it.
        ///
        /// So: capture the player's deck-local pose, engage, apply, put the player back on the same spot
        /// of the (now moved) deck, and force a physics sync before anything can query colliders.
        /// </summary>
        private void EngageSlave(ClientBoat cb)
        {
            Transform boat = cb.Boat;

            // Only ever move the player when PlayerSync has POSITIVELY confirmed they are standing on
            // this very deck — never by proximity, which dragged guests off piers and out of the water.
            //
            // The confirmation is requested on demand rather than read from the latch, because the latch
            // is refreshed when the avatar pose is sent in LateUpdate. On a fresh join the boat
            // engages in Update before a snapshot has ever latched anything, so
            // reading the latch alone would leave carry permanently false on the one frame it exists for.
            // Resolve the deck FIRST: that call is what forces PlayerSync to find the embarker this
            // frame, and the player transform hangs off the same embarker. Read in the other order and
            // the player comes back null on the first engage frame — precisely the frame this exists
            // for. (The provider is resolving too, so this ordering is belt-and-braces, not the fix.)
            Transform playerBoat = ResolveLocalBoatProvider != null
                ? ResolveLocalBoatProvider()
                : (LocalBoatProvider != null ? LocalBoatProvider() : null);
            Transform player = LocalPlayerProvider != null ? LocalPlayerProvider() : null;
            bool carry = player != null && playerBoat != null && playerBoat == boat;
            Vector3 playerLocalPos = Vector3.zero;
            Quaternion playerLocalRot = Quaternion.identity;
            if (carry)
            {
                playerLocalPos = boat.InverseTransformPoint(player.position);
                playerLocalRot = Quaternion.Inverse(boat.rotation) * player.rotation;
            }

            Vector3 posBefore = boat.position;

            // The body is on the hull or, in game 0.39, on its parent. It is the body that is placed,
            // so it must also stop answering to this machine's physics.
            cb.Rb = FindBody(boat);
            cb.OwnsBody = false;
            cb.HaveLastRot = false;
            cb.PhysicalVelocity = cb.Velocity = cb.PhysicalAngularVelocity = cb.AngularVelocity = Vector3.zero;
            TryClaimBody(cb);
            cb.Engaged = true;

            Place(cb, playerBoat);

            if (carry)
            {
                player.position = boat.TransformPoint(playerLocalPos);
                player.rotation = boat.rotation * playerLocalRot;
            }

            // Push the new transforms into PhysX now: without this the deck's colliders stay at the old
            // pose until the next FixedUpdate, which is exactly the window a player falls through.
            Physics.SyncTransforms();

            float correction = Vector3.Distance(posBefore, boat.position);
            Plugin.Logger.LogInfo("[BoatSync] Client boat #" + cb.Index + " in slave mode: correction=" +
                                  correction.ToString("F1") + " m, carriedPlayer=" + carry +
                                  ", body=" + (cb.Rb == null ? "none" : cb.Rb.transform == boat ? "hull" : "'" + cb.Rb.name + "'") +
                                  (cb.Rb != null && !cb.OwnsBody ? " (driven by another hull)" : "") +
                                  ", physSwitcher=" + (cb.PhysSwitcher != null));
            if (correction > 2000f)
                Plugin.Logger.LogWarning("[BoatSync] Boat #" + cb.Index + " correction is " +
                                         correction.ToString("F0") + " m - the client very likely loaded a " +
                                         "different world than the host's.");
        }

        /// <summary>
        /// The nearest <c>Rigidbody</c> on the hull or above it. Walked by hand because
        /// <c>GetComponentInParent</c> skips inactive objects, and <c>BoatHorizonPerformanceSwitcher</c>
        /// deactivates exactly that object — the body — on a distant boat, which is still engaged.
        /// </summary>
        private struct HullInBodyPose
        {
            public Vector3 Offset;
            public Quaternion Rotation;
        }

        private static readonly Dictionary<ushort, HullInBodyPose> _hullInBodyByBoat = new Dictionary<ushort, HullInBodyPose>();

        internal static Rigidbody FindBody(Transform hull)
        {
            for (Transform t = hull; t != null; t = t.parent)
            {
                var rb = t.GetComponent<Rigidbody>();
                if (rb != null) return rb;
            }
            return null;
        }

        internal static Transform ResolveSaveableBody(Transform hull, Rigidbody rb = null)
        {
            if (rb != null) return rb.transform;
            if (hull == null) return null;
            Rigidbody parentRb = FindBody(hull);
            if (parentRb != null) return parentRb.transform;
            for (Transform t = hull; t != null; t = t.parent)
            {
                var saveable = t.GetComponent<SaveableObject>();
                if (saveable != null) return saveable.transform;
            }
            return hull;
        }

        internal static void TryCacheHullInBody(ushort boatIndex, Transform hull, Transform body)
        {
            if (hull == null || body == null || boatIndex == BoatLocator.NoBoat) return;
            var entry = new HullInBodyPose
            {
                Offset = Quaternion.Inverse(body.rotation) * (hull.position - body.position),
                Rotation = Quaternion.Inverse(body.rotation) * hull.rotation,
            };
            _hullInBodyByBoat[boatIndex] = entry;
        }

        internal static bool TryGetCachedHullInBody(ushort boatIndex, out Vector3 hullOffset, out Quaternion hullRot)
        {
            if (boatIndex != BoatLocator.NoBoat && _hullInBodyByBoat.TryGetValue(boatIndex, out HullInBodyPose entry))
            {
                hullOffset = entry.Offset;
                hullRot = entry.Rotation;
                return true;
            }
            hullOffset = Vector3.zero;
            hullRot = Quaternion.identity;
            return false;
        }

        /// <summary>Take the body over unless another engaged hull already drives it. Also run from
        /// <see cref="Place"/>, so a second hull under the same body takes over when the first is released.</summary>
        private bool TryClaimBody(ClientBoat cb)
        {
            if (cb.OwnsBody)
            {
                if (cb.Rb != null)
                {
                    BodyHoldOwner desired = HoldsScopedNearBoat(cb.Index) ? BodyHoldOwner.Staging : BodyHoldOwner.Slaved;
                    VesselBodyHoldTable.Instance.AcquireOrTransfer(cb.Rb, cb.Boat, cb.Index, desired);
                }
                return true;
            }
            if (cb.Rb == null || BodyDrivenByOther(cb)) return false;
            cb.OwnsBody = true;
            cb.PrevKinematic = VesselBodyHoldTable.ResolveOriginalKinematic(cb.Rb.isKinematic, ShipyardSync.HoldsPierBody(cb.Rb));
            cb.PrevInterp = cb.Rb.interpolation;
            BodyHoldOwner owner = HoldsScopedNearBoat(cb.Index) ? BodyHoldOwner.Staging : BodyHoldOwner.Slaved;
            VesselBodyHoldTable.Instance.AcquireOrTransfer(cb.Rb, cb.Boat, cb.Index, owner);
            return true;
        }

        private bool BodyDrivenByOther(ClientBoat cb)
        {
            foreach (var other in _clientBoats.Values)
                if (other != cb && other.Engaged && other.OwnsBody && other.Rb == cb.Rb) return true;
            return false;
        }

        internal static void SnapDetachedAnchorIfStretched(Transform hull, Transform body)
        {
            if (hull == null) return;
            RopeControllerAnchor anchorCtrl = hull.GetComponentInChildren<RopeControllerAnchor>(true);
            if (anchorCtrl == null || anchorCtrl.joint == null) return;
            Transform anchorTr = anchorCtrl.joint.transform;
            Anchor anchor = anchorCtrl.joint.GetComponent<Anchor>();
            AnchorSync.PinHawseConnectedAnchor(anchor, anchorCtrl.joint);
            Vector3 refPos = AnchorSync.TryComputeHawseWorldPos(hull, anchorCtrl, anchorCtrl.joint, anchorTr.rotation, out Vector3 hawseWorld)
                ? hawseWorld
                : anchorCtrl.transform.position;
            float maxReach = Mathf.Max(75f, anchorCtrl.maxLength + 25f);
            Vector3 anchorBasis = body != null ? body.position : hull.position;
            if ((anchorTr.position - anchorBasis).sqrMagnitude > maxReach * maxReach)
            {
                if (anchor != null)
                {
                    AnchorSync.PlaceAnchorBody(anchor, refPos, anchorTr.rotation);
                }
                else
                {
                    anchorTr.position = refPos;
                    Rigidbody anchorRb = anchorCtrl.joint.GetComponent<Rigidbody>();
                    if (anchorRb != null)
                    {
                        if (!anchorRb.isKinematic)
                        {
                            anchorRb.velocity = Vector3.zero;
                            anchorRb.angularVelocity = Vector3.zero;
                        }
                        anchorRb.position = refPos;
                    }
                }
            }
        }

        private static bool IsLocalBody(ClientBoat cb, Transform localBoat) =>
            localBoat != null && (localBoat == cb.Boat || (cb.Rb != null && localBoat.IsChildOf(cb.Rb.transform)));

        // Multiple hull indices can share a body. Only its actual driver knows
        // the logical height, including during a change of authority.
        private Vector3 LogicalRealPosition(Transform target, Rigidbody rb)
        {
            Vector3 position = target.position;
            if (_clientBoats.Count > 0 && rb != null)
            {
                foreach (var owner in _clientBoats.Values)
                {
                    if (!owner.OwnsBody || owner.VisualYOffset == 0f || owner.Rb != rb) continue;
                    position.y = owner.LogicalY + (position.y - rb.transform.position.y);
                    break;
                }
            }
            return CoordSpace.LocalToReal(position);
        }

        private static void RestoreLogicalY(ClientBoat cb)
        {
            if (cb.VisualYOffset == 0f) return;
            if (cb.OwnsBody && cb.Rb != null)
            {
                Transform body = cb.Rb.transform;
                Vector3 pos = body.position;
                pos.y = cb.LogicalY;
                body.position = pos;
            }
            cb.VisualYOffset = 0f;
        }

        private void AdoptPausedNativeMotion(ClientBoat cb)
        {
            if (!CoordSpace.Ready || !cb.Engaged || !cb.OwnsBody || cb.Rb == null || cb.Boat == null || !cb.Rb.isKinematic ||
                !VesselBodyHoldTable.Instance.IsHeldBy(cb.Rb, BodyHoldOwner.Slaved) || HoldsScopedNearBoat(cb.Index)) return;
            if (cb.Net.TryGetPausedPhysicsAtPose(cb.RenderTick, LogicalRealPosition(cb.Boat, cb.Rb),
                cb.Boat.rotation, out Vector3 physical))
                cb.PhysicalVelocity = physical;
        }

        private void RestoreClientBoat(ClientBoat cb)
        {
            if (cb == null) return;
            AdoptPausedNativeMotion(cb);
            RestoreLogicalY(cb);

            // Nothing was taken over if we never engaged — restoring would clobber vanilla state.
            if (cb.Engaged)
            {
                if (cb.Rb != null && cb.OwnsBody)
                {
                    SnapDetachedAnchorIfStretched(cb.Boat, cb.Rb.transform);
                    VesselBodyHoldTable.Instance.ReleaseToNative(cb.Rb, applyVelocity: true,
                        cb.PhysicalVelocity, cb.PhysicalAngularVelocity);
                }
                cb.Engaged = false;
            }

            cb.Waves.Clear();
            cb.Net.Clear();
            cb.RemotePose = default;
            cb.Rb = null;
            cb.OwnsBody = false;
            cb.PhysSwitcher = null;
            cb.Boat = null;
        }

        /// <summary>
        /// BoatPhysicsSwitcher.LateUpdate unconditionally re-enables Rigidbody interpolation every
        /// frame (our one-time interpolation=None in EnsureClientBoat never sticks). While the boat
        /// is slaved we disable the whole component — with isKinematic=true its pause/restore logic
        /// is a no-op anyway — and restore its enabled state on release.
        /// </summary>
        private void TrySetSwitcherEnabled(ClientBoat cb, bool slave)
        {
            try
            {
                if (cb == null || cb.Boat == null) return;
                var beh = FindSwitcher(cb) as Behaviour;
                if (beh == null) return;

                if (slave)
                {
                    cb.PrevSwitcherEnabled = beh.enabled;
                    beh.enabled = false;
                }
                else
                {
                    beh.enabled = cb.PrevSwitcherEnabled;
                }
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[BoatSync] BoatPhysicsSwitcher enable-toggle failed: " + e.Message);
            }
        }

        /// <summary>
        /// <c>BoatPhysicsSwitcher</c> sits beside the body (game 0.39: on the hull's parent, where
        /// <c>BoatHorizon</c> reads it), so it is looked up on the body first and under the hull only
        /// as a fallback.
        /// </summary>
        private static Component FindSwitcher(ClientBoat cb)
        {
            if (cb.PhysSwitcher != null) return cb.PhysSwitcher;
            if (_physSwitcherType == null)
                _physSwitcherType = Type.GetType("BoatPhysicsSwitcher, Assembly-CSharp");
            if (_physSwitcherType == null) return null;
            Component found = cb.Rb != null ? cb.Rb.GetComponent(_physSwitcherType) : null;
            if (found == null) found = cb.Boat.GetComponentInChildren(_physSwitcherType);
            cb.PhysSwitcher = found;
            return found;
        }

        private static System.Reflection.FieldInfo _physPausedField;
        private static System.Reflection.PropertyInfo _physPausedProp;
        private static bool _physPausedResolved;

        private static void EnsurePhysicsPausedMember()
        {
            if (_physSwitcherType == null)
                _physSwitcherType = Type.GetType("BoatPhysicsSwitcher, Assembly-CSharp");
            if (_physSwitcherType != null && !_physPausedResolved)
            {
                _physPausedResolved = true;
                _physPausedField = _physSwitcherType.GetField("paused");
                _physPausedProp = _physPausedField == null ? _physSwitcherType.GetProperty("paused") : null;
            }
        }

        private void TrySetPhysicsPaused(ClientBoat cb, bool paused, bool restore = false)
        {
            try
            {
                if (cb == null || cb.Boat == null) return;
                if (FindSwitcher(cb) == null) return;

                EnsurePhysicsPausedMember();
                if (_physPausedField == null && _physPausedProp == null) return;

                if (!restore)
                    cb.PrevPaused = _physPausedField != null
                        ? (bool)_physPausedField.GetValue(cb.PhysSwitcher)
                        : (bool)_physPausedProp.GetValue(cb.PhysSwitcher, null);

                bool target = restore ? cb.PrevPaused : paused;
                if (_physPausedField != null) _physPausedField.SetValue(cb.PhysSwitcher, target);
                else _physPausedProp.SetValue(cb.PhysSwitcher, target, null);
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[BoatSync] BoatPhysicsSwitcher.paused unavailable: " + e.Message);
            }
        }

        /// <summary>Client: the boat under this saveable is no longer owned (another mod took it back),
        /// so the host stops streaming it. Hand its body back to the game's physics, as on disconnect;
        /// otherwise it stays a kinematic copy frozen at the host's last pose.</summary>
        public void ReleaseBoat(Transform root)
        {
            if (root == null) return;
            var gone = new List<ushort>();
            foreach (var pair in _clientBoats)
            {
                var boat = pair.Value.Boat;
                if (boat != null && (boat == root || boat.IsChildOf(root))) gone.Add(pair.Key);
            }
            foreach (ushort index in gone)
            {
                RestoreClientBoat(_clientBoats[index]);
                _clientBoats.Remove(index);
                Plugin.Logger.LogInfo("[BoatSync] Boat #" + index + " released: no longer owned");
            }
        }

        internal void ResetRemotePoseReadiness()
        {
            foreach (var cb in _clientBoats.Values) cb.RemotePose = default;
        }

        internal void ResetRemotePoseReadiness(ushort index)
        {
            if (_clientBoats.TryGetValue(index, out var cb)) cb.RemotePose = default;
        }

        internal bool HasAppliedRemotePose(ushort index) =>
            _clientBoats.TryGetValue(index, out var cb) && cb.Engaged && cb.RemotePose.Ready &&
            cb.Boat != null && cb.Boat == BoatLocator.FindByIndex(index);

        public void DisengageSlave(ushort boatIndex)
        {
            if (_clientBoats.TryGetValue(boatIndex, out var cb))
            {
                RestoreClientBoat(cb);
                _clientBoats.Remove(boatIndex);
            }
        }

        /// <summary>
        /// Transfers a boat leaving this bubble into <see cref="BodyHoldOwner.HorizonIdle"/> so
        /// <see cref="_clientBoats"/> and <see cref="DrivesBody"/> do not leak stale entries,
        /// while the underlying Rigidbody stays safely kinematic until FarBoatRenderer takes over
        /// or local promotion restores native simulation.
        /// </summary>
        public void ReleaseOutOfBubbleToHorizonIdle(ushort boatIndex)
        {
            Transform hull = null;
            Rigidbody rb = null;
            if (_clientBoats.TryGetValue(boatIndex, out var cb))
            {
                RestoreLogicalY(cb);
                hull = cb.Boat;
                rb = cb.Rb ?? (hull != null ? FindBody(hull) : null);
                if (rb != null && (cb.OwnsBody || !BodyDrivenByOther(cb)))
                    VesselBodyHoldTable.Instance.AcquireOrTransfer(rb, hull, boatIndex, BodyHoldOwner.HorizonIdle);
                cb.Engaged = false;
                cb.Net.Clear();
                cb.Waves.Clear();
                cb.RemotePose = default;
                cb.Rb = null;
                cb.OwnsBody = false;
                cb.PhysSwitcher = null;
                cb.Boat = null;
                _clientBoats.Remove(boatIndex);
                return;
            }
            hull = GetBoatByIndex(boatIndex);
            rb = hull != null ? FindBody(hull) : null;
            if (rb != null)
                VesselBodyHoldTable.Instance.AcquireOrTransfer(rb, hull, boatIndex, BodyHoldOwner.HorizonIdle);
        }

        public bool TryGetSimulatedPose(ushort boatIndex, out Vector3 realPos, out Quaternion rot, out Vector3 linVel, out Vector3 angVel)
        {
            Transform boat = GetBoatByIndex(boatIndex);
            if (boat == null)
            {
                realPos = Vector3.zero;
                rot = Quaternion.identity;
                linVel = Vector3.zero;
                angVel = Vector3.zero;
                return false;
            }
            Rigidbody rb = FindBody(boat);
            realPos = LogicalRealPosition(boat, rb);
            rot = boat.rotation;
            linVel = rb != null ? rb.velocity : Vector3.zero;
            angVel = rb != null ? rb.angularVelocity : Vector3.zero;
            return true;
        }

        public bool TryGetSimulatedBodyPose(ushort boatIndex, out Vector3 realPos, out Quaternion rot, out Vector3 linVel, out Vector3 angVel)
        {
            Transform boat = GetBoatByIndex(boatIndex);
            if (boat == null)
            {
                realPos = Vector3.zero;
                rot = Quaternion.identity;
                linVel = Vector3.zero;
                angVel = Vector3.zero;
                return false;
            }
            Rigidbody rb = FindBody(boat);
            Transform body = ResolveSaveableBody(boat, rb);
            TryCacheHullInBody(boatIndex, boat, body);
            realPos = LogicalRealPosition(body, rb);
            rot = body.rotation;
            if (rb != null && rb.isKinematic && _clientBoats.TryGetValue(boatIndex, out ClientBoat engagedCb) &&
                engagedCb.Engaged && engagedCb.Rb == rb)
            {
                AdoptPausedNativeMotion(engagedCb);
                linVel = engagedCb.PhysicalVelocity;
                angVel = engagedCb.PhysicalAngularVelocity;
            }
            else
            {
                linVel = rb != null ? rb.velocity : Vector3.zero;
                angVel = rb != null ? rb.angularVelocity : Vector3.zero;
            }
            return true;
        }

        public bool FreezeForHandover(ushort boatIndex, out Vector3 realPos, out Quaternion rot, out Vector3 linVel, out Vector3 angVel)
        {
            var dedicated = Runtime.CoopBehaviour.Instance?.Dedicated;
            bool scoped = dedicated?.SupportsScopedAuthorityV1 == true;
            if (scoped) dedicated.FarBoats.ReleasePhysicsForScopedNear(boatIndex);
            if (_clientBoats.TryGetValue(boatIndex, out var previous)) RestoreLogicalY(previous);

            if (!TryGetSimulatedBodyPose(boatIndex, out realPos, out rot, out linVel, out angVel))
                return false;

            Transform boat = GetBoatByIndex(boatIndex);
            if (boat == null) return false;

            Transform playerBoat = ResolveLocalBoatProvider != null
                ? ResolveLocalBoatProvider()
                : (LocalBoatProvider != null ? LocalBoatProvider() : null);
            Transform player = LocalPlayerProvider != null ? LocalPlayerProvider() : null;
            bool carry = player != null && playerBoat != null && playerBoat == boat;
            Vector3 playerLocalPos = Vector3.zero;
            Quaternion playerLocalRot = Quaternion.identity;
            if (carry)
            {
                playerLocalPos = boat.InverseTransformPoint(player.position);
                playerLocalRot = Quaternion.Inverse(boat.rotation) * player.rotation;
            }

            if (_clientBoats.TryGetValue(boatIndex, out ClientBoat cb))
            {
                if (cb.Boat != boat)
                {
                    RestoreClientBoat(cb);
                    cb = new ClientBoat { Index = boatIndex, Boat = boat };
                    _clientBoats[boatIndex] = cb;
                }
            }
            else
            {
                cb = new ClientBoat { Index = boatIndex, Boat = boat };
                _clientBoats[boatIndex] = cb;
            }
            if (cb.Rb == null) cb.Rb = FindBody(boat);
            cb.Waves.Clear();
            cb.RemotePose = default;
            cb.HaveLastRot = false;
            cb.PhysicalVelocity = cb.Velocity = linVel;
            cb.PhysicalAngularVelocity = cb.AngularVelocity = angVel;
            TryClaimBody(cb);
            cb.Engaged = true;
            if (scoped) PinScopedNearBody(cb);

            if (CoordSpace.Ready)
            {
                long seedTick = _clock.ServerTick;
                double localNow = _clock.LocalTimeMs;
                double serverNow = localNow + _clock.OffsetMs;
                Vector3 hullRealPos = LogicalRealPosition(boat, cb.Rb);
                Quaternion hullRot = boat.rotation;
                float motionRate = CaptureMotionRate();
                cb.Net.Clear();
                cb.Playback.Reset();
                cb.Net.Push(seedTick, hullRealPos, hullRot, linVel, motionRate);
                cb.Waves.Push(seedTick, 0f);
                cb.Playback.Observe(seedTick, serverNow, localNow);
                cb.LastRecvPos = hullRealPos;
                cb.LastRecvRot = hullRot;
                cb.LastRecvTick = seedTick;
                cb.HaveRecvPose = true;
                cb.RenderTick = seedTick;
                if (cb.Rb != null)
                {
                    cb.LastBodyRot = cb.Rb.transform.rotation;
                    cb.LastRotationTick = seedTick;
                    cb.HaveLastRot = true;
                }
            }
            SetMotion(cb);

            if (carry)
            {
                player.position = boat.TransformPoint(playerLocalPos);
                player.rotation = boat.rotation * playerLocalRot;
            }
            Physics.SyncTransforms();
            return true;
        }

        internal bool StageScopedHandoverPose(ushort boatIndex, VesselHandoverSnapshotMsg snap)
        {
            if (snap == null || !FreezeForHandover(boatIndex, out _, out _, out _, out _) ||
                !_clientBoats.TryGetValue(boatIndex, out var cb) || !cb.OwnsBody || cb.Rb == null ||
                cb.Boat == null || FindBody(cb.Boat) != cb.Rb || !cb.Rb.isKinematic)
                return false;

            var hull = cb.Boat;
            var player = LocalPlayerProvider?.Invoke();
            var aboard = ResolveLocalBoatProvider != null ? ResolveLocalBoatProvider() : LocalBoatProvider?.Invoke();
            bool carry = player != null && hull != null && aboard == hull;
            Vector3 localPlayer = carry ? hull.InverseTransformPoint(player.position) : Vector3.zero;
            Quaternion relative = carry ? Quaternion.Inverse(hull.rotation) * player.rotation : Quaternion.identity;
            cb.Rb.transform.SetPositionAndRotation(CoordSpace.RealToLocal(snap.RealPos), snap.Rot);

            // FreezeForHandover seeded the buffer with the old pose. Pin the
            // kinematic representation to the staged baseline until Grant.
            cb.Net.Clear();
            cb.Playback.Reset();
            cb.PhysicalVelocity = cb.Velocity = Vector3.zero;
            cb.PhysicalAngularVelocity = cb.AngularVelocity = Vector3.zero;
            cb.LastRecvPos = CoordSpace.LocalToReal(hull.position);
            cb.LastRecvRot = hull.rotation;
            cb.LastRecvTick = snap.Tick;
            cb.Net.Push(snap.Tick, cb.LastRecvPos, cb.LastRecvRot, Vector3.zero);
            cb.Waves.Clear();
            cb.Waves.Push(snap.Tick, 0f);
            cb.RenderTick = snap.Tick;
            cb.HaveRecvPose = true;
            if (carry)
            {
                player.position = hull.TransformPoint(localPlayer);
                player.rotation = hull.rotation * relative;
            }
            Physics.SyncTransforms();
            return cb.Rb.isKinematic;
        }

        internal bool TryPromoteScopedHandover(ushort boatIndex, Transform hull, Rigidbody stagedBody,
            VesselHandoverSnapshotMsg snap, bool holdPierPreview = false)
        {
            if (snap == null || hull == null || stagedBody == null || hull != GetBoatByIndex(boatIndex) ||
                !_clientBoats.TryGetValue(boatIndex, out var cb) || cb.Boat != hull || !cb.OwnsBody ||
                cb.Rb != stagedBody || FindBody(hull) != stagedBody || !stagedBody.isKinematic)
                return false;

            if (!PromoteToDynamicLeader(boatIndex, snap.RealPos, snap.Rot, snap.LinearVel, snap.AngularVel,
                    holdKinematic: holdPierPreview))
                return false;
            if (stagedBody != null && FindBody(hull) == stagedBody &&
                (holdPierPreview ? stagedBody.isKinematic : !stagedBody.isKinematic))
            {
                if (holdPierPreview) ShipyardSync.ReassertPierBodyHold(boatIndex, stagedBody);
                return true;
            }
            // Do not publish from a replacement body or a promotion that left it kinematic.
            FreezeForHandover(boatIndex, out _, out _, out _, out _);
            return false;
        }

        internal static bool NeedsCargoHold(bool cached, bool settled, bool kinematic)
            => cached || (kinematic && !settled);

        internal static bool WaitingForCargo(Transform boat)
        {
            var items = boat.GetComponent<BoatLocalItems>() ?? boat.GetComponentInParent<BoatLocalItems>()
                ?? boat.GetComponentInChildren<BoatLocalItems>(true);
            if (items == null) return false;
            // Only a kinematic body advances the vanilla ten-frame settling counter.
            var body = items.GetComponent<Rigidbody>();
            bool kinematic = body != null && body.isKinematic;
            bool cached = items.HasLocalItems();
            bool settled = items.SafeToEnableBoatPhysics();
            // If cachedItems is already null while itemsLoaded remained false, BoatLocalItems.FixedUpdate
            // would never advance fixedFramesAfterSpawning and physics would deadlock kinematic forever.
            if (!cached && !settled && kinematic)
                items.SetItemsLoaded(true);
            if (!NeedsCargoHold(cached, settled, kinematic))
                return false;
            var horizon = HullHorizon.Of(items) ?? items.GetComponentInParent<BoatHorizon>();
            if (horizon != null) NpcBoatPatches.ClearCooldown(horizon);
            return true;
        }

        public bool PromoteToDynamicLeader(ushort boatIndex, Vector3 realPos, Quaternion rot, Vector3 linVel, Vector3 angVel,
            bool holdKinematic = false)
        {
            Transform boat = GetBoatByIndex(boatIndex);
            if (boat == null) return false;
            var dedicated = Runtime.CoopBehaviour.Instance?.Dedicated;
            if (dedicated?.SupportsScopedAuthorityV1 == true) dedicated.FarBoats.ReleasePhysicsForScopedNear(boatIndex);
            if (_clientBoats.TryGetValue(boatIndex, out var previous)) RestoreLogicalY(previous);

            Transform playerBoat = ResolveLocalBoatProvider != null
                ? ResolveLocalBoatProvider()
                : (LocalBoatProvider != null ? LocalBoatProvider() : null);
            Transform player = LocalPlayerProvider != null ? LocalPlayerProvider() : null;
            bool carry = player != null && playerBoat != null && playerBoat == boat;
            Vector3 playerLocalPos = Vector3.zero;
            Quaternion playerLocalRot = Quaternion.identity;
            if (carry)
            {
                playerLocalPos = boat.InverseTransformPoint(player.position);
                playerLocalRot = Quaternion.Inverse(boat.rotation) * player.rotation;
            }

            // A transfer can time out before the island loads. Complete the network handover,
            // but leave the body to BoatHorizon until BoatLocalItems has unpacked its cache.
            bool waitForCargo = WaitingForCargo(boat);
            Rigidbody rb = FindBody(boat);
            // Transfer this exact body directly. Restoring it to vanilla first would
            // apply the replica velocity and rebind its springs at the old pose.
            if (previous != null && rb != null && previous.Rb == rb)
                previous.OwnsBody = false;
            DisengageSlave(boatIndex);

            Vector3 targetLocalPos = CoordSpace.RealToLocal(realPos);
            bool bodyDrivenByOther = false;
            if (rb != null)
            {
                foreach (var other in _clientBoats.Values)
                {
                    if (other.Engaged && other.OwnsBody && other.Rb == rb)
                    {
                        bodyDrivenByOther = true;
                        break;
                    }
                }
            }

            if (rb != null && !bodyDrivenByOther)
            {
                Transform body = rb.transform;
                TryCacheHullInBody(boatIndex, boat, body);
                // The safety monitor and native joints read the physics pose before
                // the final SyncTransforms. A Transform write alone can still be queued.
                rb.position = targetLocalPos;
                rb.rotation = rot;
                body.SetPositionAndRotation(targetLocalPos, rot);

                if (_physSwitcherType == null)
                    _physSwitcherType = Type.GetType("BoatPhysicsSwitcher, Assembly-CSharp");
                if (_physSwitcherType != null)
                {
                    Component sw = rb.GetComponent(_physSwitcherType) ?? boat.GetComponentInChildren(_physSwitcherType);
                    if (sw != null)
                    {
                        EnsurePhysicsPausedMember();
                        try
                        {
                            if (_physPausedField != null) _physPausedField.SetValue(sw, false);
                            else if (_physPausedProp != null) _physPausedProp.SetValue(sw, false, null);
                        }
                        catch { }
                        if (sw is Behaviour swBeh) swBeh.enabled = true;
                    }
                }

                SnapDetachedAnchorIfStretched(boat, body);
                rb.isKinematic = waitForCargo || holdKinematic;
                rb.interpolation = RigidbodyInterpolation.Interpolate;
                if (!waitForCargo && !holdKinematic)
                {
                    rb.velocity = linVel;
                    rb.angularVelocity = angVel;
                }
                VesselBodyHoldTable.Instance.ReleaseForPromotion(rb);
                ResetSafetyMonitor(body);
                var horizon = HullHorizon.Of(boat) ?? HullHorizon.Of(rb);
                if (horizon != null)
                {
                    horizon.closeToPlayer = true;
                    NpcBoatPatches.ClearCooldown(horizon);
                }
            }
            else if (rb == null)
            {
                boat.SetPositionAndRotation(targetLocalPos, rot);
            }

            if (carry)
            {
                player.position = boat.TransformPoint(playerLocalPos);
                player.rotation = boat.rotation * playerLocalRot;
            }
            Physics.SyncTransforms();
            return true;
        }

        internal static void ResetSafetyMonitor(Transform body)
        {
            if (body == null) return;
            try
            {
                var monitor = body.GetComponent<RigidbodySafetyMonitor>();
                if (monitor != null) monitor.ResetSafeState();
            }
            catch { }
        }

        /// <summary>
        /// Remote / slaved client: snap an interpolated boat immediately after an authoritative
        /// recovery or debug teleport so it does not streak across the ocean from its old pose.
        /// </summary>
        internal void SnapSlavedVesselImmediate(ushort boatIndex, Vector3 realPos, Quaternion rot)
        {
            if (!CoordSpace.Ready) return;
            Transform hull = GetBoatByIndex(boatIndex);
            Transform body = hull != null ? (ResolveSaveableBody(hull) ?? hull) : null;
            Vector3 localPos = CoordSpace.RealToLocal(realPos);
            if (_clientBoats.TryGetValue(boatIndex, out ClientBoat cb) && cb != null)
            {
                long seedTick = _clock.ServerTick;
                cb.Net.Clear();
                cb.Playback.Reset();
                cb.Waves.Clear();
                cb.VisualYOffset = 0f;
                cb.LogicalY = localPos.y;
                cb.PhysicalVelocity = cb.Velocity = Vector3.zero;
                cb.PhysicalAngularVelocity = cb.AngularVelocity = Vector3.zero;
                cb.LastRecvPos = realPos;
                cb.LastRecvRot = rot;
                cb.LastRecvTick = seedTick;
                cb.RenderTick = seedTick;
                cb.HaveRecvPose = true;
                cb.Net.Push(seedTick, realPos, rot, Vector3.zero);
                cb.Waves.Push(seedTick, 0f);
                if (cb.Rb != null)
                {
                    cb.Rb.position = localPos;
                    cb.Rb.rotation = rot;
                    cb.Rb.transform.SetPositionAndRotation(localPos, rot);
                    cb.LastBodyRot = rot;
                    cb.LastRotationTick = seedTick;
                    cb.HaveLastRot = true;
                    ResetSafetyMonitor(cb.Rb.transform);
                }
                else if (body != null)
                {
                    body.SetPositionAndRotation(localPos, rot);
                    ResetSafetyMonitor(body);
                }
            }
            else if (body != null)
            {
                Rigidbody rb = body.GetComponent<Rigidbody>();
                if (rb != null)
                {
                    rb.position = localPos;
                    rb.rotation = rot;
                    if (!rb.isKinematic)
                    {
                        rb.velocity = Vector3.zero;
                        rb.angularVelocity = Vector3.zero;
                    }
                }
                body.SetPositionAndRotation(localPos, rot);
                ResetSafetyMonitor(body);
            }
            if (hull != null && body != null)
                SnapDetachedAnchorIfStretched(hull, body);
            Physics.SyncTransforms();
        }

        internal Transform TryGetBoatBodyTransform(ushort boatIndex)
        {
            Transform hull = GetBoatByIndex(boatIndex);
            if (hull == null) return null;
            Rigidbody rb = FindBody(hull);
            return rb != null ? rb.transform : hull;
        }

        internal bool TryGetRenderedPhysicalVelocity(Rigidbody body, out Vector3 velocity)
        {
            velocity = Vector3.zero;
            if (body == null) return false;
            foreach (var cb in _clientBoats.Values)
            {
                if (!cb.Engaged || !cb.OwnsBody || cb.Rb != body || !ShouldSlaveBoat(cb.Index) || HoldsScopedNearBoat(cb.Index) ||
                    !VesselBodyHoldTable.Instance.IsHeldBy(body, BodyHoldOwner.Slaved)) continue;
                // No grounding alarm for an immobile paused presentation, even if its native momentum is retained.
                if (cb.Velocity.sqrMagnitude > 0f && Runtime.CoopBehaviour.Instance?.HostPause?.Frozen != true && Time.timeScale > 0f)
                    velocity = cb.PhysicalVelocity;
                return true;
            }
            return false;
        }

        internal Vector3 GetAuthoritativeVelocity(ushort boatIndex)
        {
            if (_clientBoats.TryGetValue(boatIndex, out ClientBoat cb) && cb.Engaged)
                return cb.Velocity;
            Transform hull = GetBoatByIndex(boatIndex);
            if (hull != null)
            {
                Rigidbody rb = FindBody(hull);
                if (rb != null) return rb.velocity;
            }
            return Vector3.zero;
        }

        public void Clear()
        {
            foreach (var cb in _clientBoats.Values)
                RestoreClientBoat(cb);
            _clientBoats.Clear();
            _groupPlayback.Reset(preservePosition: false);
            _groupSamples.Clear();
            _groupWasPaused = false;
            _groupAdvancedFrame = -1;
            VesselBodyHoldTable.Instance.Clear();
            OceanSurfaceEvaluator.Clear();
            _hostBoats.Clear();
            _hullInBodyByBoat.Clear();
            _warnedUnknown.Clear();
            IgnoredImpacts = IgnoredOverflows = 0;
            _firstBoatNetId = 0;
            _sendTimer = 0f;
            _refreshTimer = 0f;
            _hasPublishedPauseSnapshots = false;
            // The session (and possibly the loaded world) is going away — never serve a stale enumeration.
            BoatLocator.Invalidate();
        }
    }
}
