using System;
using System.Collections.Generic;
using HarmonyLib;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Replicates mooring and unmooring at docks.
    ///
    /// <para>Decompile facts: a rope <c>IsMoored()</c> iff <c>mooredToSpring != null</c>;
    /// the state-changing methods are <c>Unmoor()</c> (triggered by <c>OnPickup</c> — grabbing the
    /// moored rope) and <c>MoorTo(GPButtonDockMooring)</c> (triggered by <c>OnTriggerEnter</c> when
    /// the rope touches a dock). Polling those was unreliable, so we <b>Harmony-patch the two
    /// methods directly</b> and relay the action through the host (F3 authority).</para>
    ///
    /// <para>The rope is addressed by its index in its own <c>BoatMooringRopes.ropes</c> (identical
    /// on both machines — same ship). A mooring target dock is addressed by its real-space position;
    /// the receiver snaps to the nearest <c>GPButtonDockMooring</c> (docks are static). On the client
    /// mooring is cosmetic (its boat is a kinematic puppet) — only the host's spring holds the
    /// authoritative boat — but unmooring on the client must reach the host so the boat can sail.</para>
    ///
    /// <para>The dock of a moored rope comes from its spring (<c>mooredToSpring</c> sits on the
    /// dock button's own GameObject), never from the rope's parent: game 0.40.1 parents every
    /// moored rope to <c>Refs.shiftingWorld</c>. See <see cref="DockFor"/>.</para>
    /// </summary>
    public sealed partial class MooringSync
    {
        public static MooringSync Instance { get; private set; }

        private readonly Transform _boundBoat;
        private readonly ushort _boatId = BoatLocator.NoBoat;
        private uint _layoutHash;
        private readonly BoatContexts<MooringSync> _fleet;

        private readonly NetClock _clock;
        private Transform _cachedBoat;
        private BoatMooringRopes _bm;
        private const float RopeSearchSeconds = 1f;
        private float _nextRopeSearch;
        // Stable rope -> index map. Needed because MoorTo() reparents the rope away from the boat
        // (game 0.40: under the dock's spring; 0.40.1: to Refs.shiftingWorld), so walking up the
        // hierarchy no longer reaches BoatMooringRopes; the map doesn't care.
        private readonly System.Collections.Generic.Dictionary<PickupableBoatMooringRope, int> _ropeIndex
            = new System.Collections.Generic.Dictionary<PickupableBoatMooringRope, int>();

        private static bool _applying;   // guard: don't re-forward an action we're applying
        private float _suppressLocalUntil;
        private float _snapshotTimer;
        private static uint _nextRequestId; // Never reuse after a boat context is replaced.
        private readonly Dictionary<ushort, PendingMooringState<MooringStateMsg>> _clientStates
            = new Dictionary<ushort, PendingMooringState<MooringStateMsg>>();
        private readonly HashSet<ushort> _missingApplyDock = new HashSet<ushort>();
        private readonly HashSet<ushort> _missingSendDock = new HashSet<ushort>();
        private readonly Func<MooringStateMsg, bool> _applyClientMsg;
        private float _nextClientDockRetry;

        private sealed class PendingLengthSend
        {
            internal PickupableBoatMooringRope Rope;
            internal float LengthSq;
        }
        private const float LengthSendIntervalSeconds = 0.05f;
        private readonly Dictionary<ushort, PendingLengthSend> _pendingLength = new Dictionary<ushort, PendingLengthSend>();
        private readonly Dictionary<ushort, float> _nextLengthSendAt = new Dictionary<ushort, float>();
        private readonly List<ushort> _lengthFlushScratch = new List<ushort>();
        private readonly Dictionary<ushort, float> _remoteTargetLengthSq = new Dictionary<ushort, float>();
        private string _lastAction = "—";
        private long _lastActionTick;

        public MooringSync(NetClock clock)
        {
            _clock = clock ?? throw new ArgumentNullException(nameof(clock));
            Instance = this;
            _fleet = new BoatContexts<MooringSync>((boat, id) => new MooringSync(clock, boat, id, RecoveryFor(id)), c => c.Clear(),
                boat => BoatLayout.Stamp(MooringNodes(boat)));
        }

        private MooringSync(NetClock clock, Transform boat, ushort id, MooringRecovery recovery)
        {
            _pendingHandoverMoorings = recovery;
            _clock = clock; _boundBoat = boat; _boatId = id;
            _applyClientMsg = msg => Apply(msg.Index, msg.Kind, msg.DockReal, msg.LengthSq, "in", recordInteraction: msg.IsInteraction, dockId: msg.DockId);
            if (!ShipyardSync.Suspended(id)) Tick(0f);
        }

        public string MooringText
        {
            get
            {

                if (_fleet != null) return _fleet.Describe(c => "boat " + c._boatId + ": " + c.MooringText);
                var ropes = _bm != null ? _bm.ropes : null;
                if (ropes == null || ropes.Length == 0) return "no moorings";
                int moored = 0;
                for (int i = 0; i < ropes.Length; i++)
                    if (ropes[i] != null && ropes[i].IsMoored()) moored++;
                string act = "—";
                if (_lastActionTick != 0)
                {
                    long age = _clock.ServerTick - _lastActionTick;
                    if (age < 0) age = 0;
                    act = _lastAction + " " + age + "ms";
                }
                return moored + "/" + ropes.Length + " moored · " + act;
            }
        }

        internal void RefreshFleetNow()
        {
            if (_fleet != null) _fleet.Refresh(force: true);
        }

        public void Tick(float dt)
        {
            if (!SessionGateway.IsConnected()) return;
            if (_fleet != null) { foreach (var c in _fleet.Values) c.Tick(dt); return; }
            if (SessionGateway.DrivesRemoteBoat(_boatId)) AskResync();
            else _resyncAsked = false;
            TickPendingThrows();
            TickNativeThrowCancels();
            TickCarry(dt);
            RetryDockRequests();
            RetryHandoverMoorings();
            TickInitialStarterMooring();
            if (_kinematicHoldDeadline > 0f || IsWaitingForDockMooring)
                HoldKinematicWhileWaitingDock();
            FlushDueLengths();
            if (SessionGateway.DrivesRemoteBoat(_boatId))
            {
                AdvanceRemoteLengths(dt);
                bool retryMissing = _missingApplyDock.Count > 0 && Time.unscaledTime >= _nextClientDockRetry;
                if (retryMissing) _nextClientDockRetry = Time.unscaledTime + DockRetrySeconds;
                foreach (var entry in _clientStates)
                {
                    if (_missingApplyDock.Contains(entry.Key) && !retryMissing) continue;
                    ApplyClientState(entry.Key, entry.Value);
                }
            }
            if (SessionGateway.SimulatesBoat(_boatId) && _bm != null)
            {
                _snapshotTimer += dt;
                if (_snapshotTimer >= 1f)
                {
                    _snapshotTimer = 0f;
                    for (int i = 0; _bm.ropes != null && i < _bm.ropes.Length; i++) SendRopeState((ushort)i, periodic: true);
                }
            }
            // Keep the bound hull's stable rope map; moving onto another deck does not rebind it.
            Transform boat = _boundBoat;
            // Boats not known yet (still loading) is not "no boat" — keep the cached one.
            if (boat == null && !BoatLocator.IndicesAuthoritative) return;
            if (boat == _cachedBoat && _bm != null && _ropeIndex.Count > 0) return;
            // A hull without mooring ropes is looked at again once a second, not every frame.
            if (boat == _cachedBoat && Time.unscaledTime < _nextRopeSearch) return;
            _nextRopeSearch = Time.unscaledTime + RopeSearchSeconds;
            bool boatChanged = boat != _cachedBoat;
            _cachedBoat = boat;
            if (SessionGateway.DrivesRemoteBoat(_boatId) && boatChanged &&
                (GameState.currentlyLoading || GameState.justStarted))
                _suppressLocalUntil = Time.time + 3f;
            if (boat != null)
            {
                _bm = boat.GetComponentInChildren<BoatMooringRopes>(true);
                if (_bm == null) _bm = boat.GetComponentInParent<BoatMooringRopes>();
            }
            else
            {
                _bm = null;
            }
            RebuildIndex();
        }

        internal static void PopulateRopesFromMooringSet(BoatMooringRopes bm)
        {
            if (bm == null || bm.ropes == null || bm.mooringSet == null || bm.mooringSet.ropes == null) return;
            int count = Math.Min(bm.ropes.Length, bm.mooringSet.ropes.Length);
            for (int i = 0; i < count; i++)
            {
                if (bm.ropes[i] == null && bm.mooringSet.ropes[i] != null)
                    bm.ropes[i] = bm.mooringSet.ropes[i].GetComponent<PickupableBoatMooringRope>();
            }
        }

        private PickupableBoatMooringRope ResolveRope(ushort index)
        {
            var ropes = _bm != null ? _bm.ropes : null;
            if (ropes == null || index >= ropes.Length) { RefetchBoat(); ropes = _bm != null ? _bm.ropes : null; }
            if (ropes == null || index >= ropes.Length) return null;
            var rope = ropes[index];
            if (rope == null)
            {
                PopulateRopesFromMooringSet(_bm);
                rope = ropes[index];
                if (rope != null) _ropeIndex[rope] = index;
            }
            return rope;
        }

        private void RebuildIndex()
        {
            _ropeIndex.Clear();
            PopulateRopesFromMooringSet(_bm);
            var ropes = _bm != null ? _bm.ropes : null;
            _layoutHash = BoatLayout.MooringHash(ropes);
            if (ropes == null) return;
            for (int i = 0; i < ropes.Length; i++)
                if (ropes[i] != null) _ropeIndex[ropes[i]] = i;
        }

        private static PickupableBoatMooringRope[] MooringNodes(Transform boat)
        {
            if (boat == null) return Array.Empty<PickupableBoatMooringRope>();
            var mooring = boat.GetComponentInChildren<BoatMooringRopes>(true);
            if (mooring == null) mooring = boat.GetComponentInParent<BoatMooringRopes>();
            PopulateRopesFromMooringSet(mooring);
            return mooring != null && mooring.ropes != null ? mooring.ropes : Array.Empty<PickupableBoatMooringRope>();
        }

        internal void UnmoorAll(ushort boatIndex, Transform boat = null)
        {
            if (_fleet != null)
            {
                if (_recoveries.TryGetValue(boatIndex, out var saved)) saved.Replace(null);
                MooringSync match = null;
                foreach (var c in _fleet.Values)
                {
                    if (c._boatId == boatIndex) { match = c; break; }
                }
                if (match != null)
                {
                    match.UnmoorAll(boatIndex, boat);
                    return;
                }
            }

            Transform targetBoat = boat != null ? boat : BoatLocator.FindByIndex(boatIndex);
            if (targetBoat == null) return;
            var ropes = MooringNodes(targetBoat);
            if (ropes == null || ropes.Length == 0) return;

            bool prevApplying = _applying;
            _applying = true;
            try
            {
                using (InteractionContext.Begin(InteractionSource.RemoteApply))
                {
                    for (int i = 0; i < ropes.Length; i++)
                    {
                        PickupableBoatMooringRope rope = ropes[i];
                        if (rope == null) continue;
                        if (_fleet == null)
                        {
                            _missingApplyDock.Remove((ushort)i);
                            _remoteTargetLengthSq.Remove((ushort)i);
                        }
                        if (rope.IsMoored())
                        {
                            rope.Unmoor();
                            rope.ResetRopePos();
                        }
                    }
                }
            }
            finally
            {
                _applying = prevApplying;
            }
        }

        // Called from the Harmony postfixes when a LOCAL mooring action happens

        public void NotifyLocalUnmoor(PickupableBoatMooringRope rope) => NotifyLocal(rope, MooringKind.Unmoor, Vector3.zero, 0f);

        public void NotifyLocalMoor(PickupableBoatMooringRope rope, GPButtonDockMooring dock)
        {
            Vector3 dockReal = dock != null && CoordSpace.Ready
                ? CoordSpace.LocalToReal(dock.transform.position) : Vector3.zero;
            NotifyLocal(rope, MooringKind.Moor, dockReal, rope != null ? rope.currentRopeLengthSquared : 0f, DockIdentity(dock));
        }

        public void NotifyLocalLength(PickupableBoatMooringRope rope)
        {
            if (rope == null) return;
            if (_fleet != null)
            {
                foreach (var c in _fleet.Values)
                    if (c._ropeIndex.ContainsKey(rope)) { c.NotifyLocalLength(rope); break; }
                return;
            }
            if (_applying || InteractionContext.Suppressed) return;
            if (!SessionGateway.IsGameplayConnected()) return;
            if (SessionGateway.DrivesRemoteBoat(_boatId) &&
                (GameState.currentlyLoading || GameState.justStarted || Time.time < _suppressLocalUntil))
                return;
            int idx = IndexOf(rope);
            if (idx < 0)
            {
                Plugin.Logger.LogWarning("[MooringSync] Local Length: rope index not found (rope count in map=" + _ropeIndex.Count + ")");
                return;
            }
            if (!InteractionContext.HasInput)
            {
                if (SessionGateway.SimulatesBoat(_boatId)) SendRopeState((ushort)idx);
                return;
            }
            ushort uIdx = (ushort)idx;
            _remoteTargetLengthSq.Remove(uIdx);
            _pendingLength[uIdx] = new PendingLengthSend { Rope = rope, LengthSq = rope.currentRopeLengthSquared };
            if (!_nextLengthSendAt.TryGetValue(uIdx, out float readyAt) || Time.unscaledTime >= readyAt)
                FlushPendingLength(uIdx);
        }

        private void FlushDueLengths()
        {
            if (_pendingLength.Count == 0) return;
            _lengthFlushScratch.Clear();
            float now = Time.unscaledTime;
            foreach (var pair in _pendingLength)
            {
                if (!_nextLengthSendAt.TryGetValue(pair.Key, out float readyAt) || now >= readyAt)
                    _lengthFlushScratch.Add(pair.Key);
            }
            for (int i = 0; i < _lengthFlushScratch.Count; i++)
                FlushPendingLength(_lengthFlushScratch[i]);
            _lengthFlushScratch.Clear();
        }

        private void FlushPendingLength(ushort index)
        {
            if (!_pendingLength.TryGetValue(index, out var pending)) return;
            _pendingLength.Remove(index);
            // A tow can be severed by remote relocation between input and flush.
            if (pending.Rope == null || !pending.Rope.IsMoored()) return;
            _nextLengthSendAt[index] = Time.unscaledTime + LengthSendIntervalSeconds;
            using (InteractionContext.Begin(InteractionSource.LocalInput))
                NotifyLocal(pending.Rope, MooringKind.Length, Vector3.zero, pending.LengthSq);
        }

        private void AdvanceRemoteLengths(float dt)
        {
            if (_remoteTargetLengthSq.Count == 0 || _bm == null || _bm.ropes == null || dt <= 0f) return;
            _lengthFlushScratch.Clear();
            float alpha = 1f - Mathf.Exp(-20f * dt);
            foreach (var pair in _remoteTargetLengthSq)
            {
                ushort idx = pair.Key;
                if (idx >= _bm.ropes.Length || _pendingLength.ContainsKey(idx)) continue;
                var rope = _bm.ropes[idx];
                if (rope == null || !rope.IsMoored() || IsLocallyHeld(rope)) { _lengthFlushScratch.Add(idx); continue; }
                float target = pair.Value;
                float next = Mathf.Abs(target - rope.currentRopeLengthSquared) <= 1e-4f
                    ? target
                    : Mathf.Lerp(rope.currentRopeLengthSquared, target, alpha);
                ApplyLength(rope, next);
                if (next.Equals(target)) _lengthFlushScratch.Add(idx);
            }
            for (int i = 0; i < _lengthFlushScratch.Count; i++) _remoteTargetLengthSq.Remove(_lengthFlushScratch[i]);
            _lengthFlushScratch.Clear();
        }

        private void NotifyLocal(PickupableBoatMooringRope rope, MooringKind kind, Vector3 dockReal, float lengthSq, string dockId = "")
        {
            // A Harmony postfix MUST NOT throw into the game's interaction flow (that would leave
            // the rope half-handled — "stuck in the air"). Swallow everything.
            try
            {
                if (_fleet != null)
                {
                    foreach (var c in _fleet.Values)
                        if (c._ropeIndex.ContainsKey(rope)) { c.NotifyLocal(rope, kind, dockReal, lengthSq, dockId); break; }
                    return;
                }
                if (_applying || InteractionContext.Suppressed) return;                                   // we triggered this applying a remote action
                if (!SessionGateway.IsGameplayConnected()) return;
                if (SessionGateway.DrivesRemoteBoat(_boatId) &&
                    (GameState.currentlyLoading || GameState.justStarted || Time.time < _suppressLocalUntil))
                    return;
                int idx = IndexOf(rope);
                if (idx < 0)
                {
                    Plugin.Logger.LogWarning("[MooringSync] Local " + kind + ": rope index not found (rope count in map=" + _ropeIndex.Count + ")");
                    return;
                }

                if (!InteractionContext.HasInput)
                {
                    // Physics and world initialization update state without claiming a player action.
                    if (SessionGateway.SimulatesBoat(_boatId)) SendRopeState((ushort)idx);
                    return;
                }
                if (kind == MooringKind.Moor || kind == MooringKind.Unmoor)
                {
                    _pendingLength.Remove((ushort)idx);
                    CancelHandoverRetry(idx);
                    if (kind == MooringKind.Unmoor) CancelInitialMooring();
                }
                _remoteTargetLengthSq.Remove((ushort)idx);
                if (SessionGateway.SimulatesBoat(_boatId))
                {
                    if (_dockRequests.TryGetValue((ushort)idx, out var waiting))
                    { _dockRequests.Remove((ushort)idx); SendMissingObject(waiting.Request, waiting.Actor); }
                    SessionGateway.Send(new MooringStateMsg { BoatIndex = _boatId, LayoutHash = _layoutHash, Index = (ushort)idx, Kind = kind, DockReal = dockReal, DockId = dockId, LengthSq = lengthSq, IsInteraction = true },
                                   LiteNetLib.DeliveryMethod.ReliableOrdered);
                }
                else if (SessionGateway.DrivesRemoteBoat(_boatId))
                {
                    uint requestId = unchecked(++_nextRequestId);
                    if (requestId == 0) requestId = unchecked(++_nextRequestId);
                    ClientState((ushort)idx).BeginRequest(requestId);
                    SessionGateway.Send(new MooringRequestMsg { BoatIndex = _boatId, LayoutHash = _layoutHash, Index = (ushort)idx, Kind = kind, DockReal = dockReal, DockId = dockId, LengthSq = lengthSq, RequestId = requestId },
                                   LiteNetLib.DeliveryMethod.ReliableOrdered);
                    if (kind == MooringKind.Moor) ConsumePendingThrow((ushort)idx);
                }

                Remember("out " + kind + " #" + idx);
                if (kind == MooringKind.Moor || kind == MooringKind.Unmoor)
                    PlayerActionSoundSync.Instance?.NotifyLocal(PlayerSoundKind.GearGrab, 0, 1);
                Plugin.Logger.LogInfo("[MooringSync] Local " + kind + " boat=" + _boatId + " rope #" + idx + " -> sent");
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[MooringSync] NotifyLocal " + kind + ": " + e);
            }
        }

        // Receivers

        /// <summary>Client: apply the host's mooring action.</summary>
        public void OnMooringState(MooringStateMsg msg, LiteNetLib.NetPeer fromPeer)
        {
            if (_fleet != null)
            {
                if (!GameState.playing || GameState.currentlyLoading || !SessionGateway.IsFromServer(fromPeer)) return;
                var c = _fleet.Get(msg.BoatIndex);
                if (c != null && BoatLayout.Matches(msg.BoatIndex, msg.LayoutHash, c._layoutHash, "MooringSync")) c.OnMooringState(msg, fromPeer);
                return;
            }
            if (!SessionGateway.DrivesRemoteBoat(_boatId)) return;
            if (msg.Outcome == MooringOutcome.MissingObject)
                Plugin.Logger.LogWarning("[MooringSync] Missing object boat=" + _boatId + " rope=" + msg.Index + " request=" + msg.RequestId);
            var rope = ResolveRope(msg.Index);
            var ropes = _bm != null ? _bm.ropes : null;
            if (rope == null && ropes != null && ropes.Length > 0 && msg.Index >= ropes.Length) return;
            if (rope == null && msg.Index >= 16) return;
            var state = ClientState(msg.Index);
            if (!state.Receive(msg.RequesterNetId, msg.RequestId, SessionGateway.LocalNetId(), msg.StateAvailable ? msg : null,
                waitingTarget: msg.Outcome == MooringOutcome.WaitingForDock)) return;
            if (msg.StateAvailable && msg.Kind == MooringKind.Unmoor) CancelHandoverRetry(msg.Index);
            if (msg.StateAvailable && msg.Kind != MooringKind.Moor) _missingApplyDock.Remove(msg.Index);
            ApplyClientState(msg.Index, state);
        }

        /// <summary>Host: a client's mooring request — apply authoritatively, then relay to the others.</summary>
        public void OnMooringRequest(MooringRequestMsg msg, LiteNetLib.NetPeer fromPeer)
        {
            bool nativeMoor = msg.Kind == MooringKind.Moor && MooringCarryPatches.UsesVerifiedNativeThrow &&
                SessionGateway.IsDedicatedPlaying;
            if (nativeMoor && (!SessionGateway.IsFromServer(fromPeer) ||
                msg.Generation != BoatGenerationBook.Session.Get(msg.BoatIndex) || ShipyardSync.Suspended(msg.BoatIndex)))
                return;
            if (_fleet != null)
            {
                if (!GameState.playing || GameState.currentlyLoading) return;
                if (!SessionGateway.SimulatesBoat(msg.BoatIndex) || SessionGateway.SenderNetId() == 0) return;
                var c = _fleet.Get(msg.BoatIndex);
                if (c != null && BoatLayout.Matches(msg.BoatIndex, msg.LayoutHash, c._layoutHash, "MooringSync")) c.OnMooringRequest(msg, fromPeer);
                return;
            }
            if (!SessionGateway.SimulatesBoat(_boatId)) return;
            uint actor = SessionGateway.SenderNetId();
            if (actor == 0) return;
            Plugin.Logger.LogInfo("[MooringSync] Host received request " + msg.Kind + " boat=" + _boatId +
                " rope #" + msg.Index + " player=" + actor + " request=" + msg.RequestId);
            var ropes = _bm != null ? _bm.ropes : null;
            if (ropes == null || msg.Index >= ropes.Length || ropes[msg.Index] == null)
            { SendMissingObject(msg, actor); return; }
            if (msg.Kind == MooringKind.Length && _pendingHandoverMoorings.ContainsKey(msg.Index))
            {
                SendMissingObject(msg, actor);
                return;
            }
            Func<bool> deferredScope = null;
            if (nativeMoor)
            {
                var rope = ropes[msg.Index];
                if (rope.held != null || !_carries.TryGetValue(msg.Index * 2, out var carry) ||
                    carry.Holder != actor || !NativeMooringCarryAuthority.IsAfterPickup(msg.RequestId, carry.AcceptedPickup) ||
                    carry.AcceptedPickupLayout != msg.LayoutHash ||
                    (deferredScope = CaptureNativeThrowScope(rope, out _, out _)) == null)
                { SendMissingObject(msg, actor); return; }
            }
            _dockRequests.Remove(msg.Index);
            if (!Apply(msg.Index, msg.Kind, msg.DockReal, msg.LengthSq, "in request", applyMoorLength: false, dockId: msg.DockId))
            {
                if (_dockRequests.Count == 0) _nextDockRetry = Time.unscaledTime + DockRetrySeconds;
                _dockRequests[msg.Index] = new DeferredDock { Request = msg, Actor = actor, ScopeCurrent = deferredScope };
                SendWaitingDock(msg, actor);
                return;
            }
            if (msg.Kind == MooringKind.Moor || msg.Kind == MooringKind.Unmoor)
                CancelHandoverRetry(msg.Index);
            SendRopeState(msg.Index, actor, msg.RequestId);
            // The acknowledgement and snapshots share ReliableOrdered, including to the requester.
        }

        // Last rope state sent per index: the once-a-second pass repeats nothing that is already known.
        private readonly Dictionary<ushort, string> _ropeSent = new Dictionary<ushort, string>();
        private void SendRopeState(ushort index, uint requester = 0, uint requestId = 0, bool periodic = false)
        {
            if (!SessionGateway.SimulatesBoat(_boatId)) return;
            if (_bm == null || _bm.ropes == null || index >= _bm.ropes.Length) return;
            var rope = _bm.ropes[index];
            if (rope == null) return;
            if (_dockRequests.TryGetValue(index, out var waiting)) { if (!periodic) SendWaitingDock(waiting.Request, waiting.Actor); return; }
            var dock = DockFor(rope);
            bool moored = rope.IsMoored();
            if ((_pendingHandoverMoorings.NeedsProjection && _pendingHandoverMoorings.ChangedSinceSnapshot?.Contains(index) != true) ||
                _pendingHandoverMoorings.ContainsKey(index) ||
                (!moored && _pendingInitialMooringDeadline > 0f))
                return;
            if (moored && dock == null && CoordSpace.Ready) dock = FindDockNear(CoordSpace.LocalToReal(rope.transform.position));
            bool available = !moored || (dock != null && CoordSpace.Ready);
            if (!available)
            {
                if (_missingSendDock.Add(index))
                    Plugin.Logger.LogWarning("[MooringSync] Host state unavailable boat=" + _boatId + " rope #" + index +
                        ": moored dock or coordinate space unavailable; request=" + requestId + ". No Unmoor fabricated.");
            }
            else _missingSendDock.Remove(index);
            var state = new MooringStateMsg { BoatIndex = _boatId, LayoutHash = _layoutHash, Index = index,
                Kind = moored ? MooringKind.Moor : MooringKind.Unmoor,
                DockReal = moored && available ? CoordSpace.LocalToReal(dock.transform.position) : Vector3.zero,
                LengthSq = rope.currentRopeLengthSquared, RequesterNetId = requester, RequestId = requestId,
                StateAvailable = available, IsInteraction = requester != 0, DockId = DockIdentity(dock) };
            string signature = (byte)state.Kind + "|" + state.DockId + "|" + state.LengthSq.ToString("R") + "|" + available;
            if (periodic && _ropeSent.TryGetValue(index, out var sent) && sent == signature) return;
            _ropeSent[index] = signature;
            SessionGateway.Send(state, LiteNetLib.DeliveryMethod.ReliableOrdered);
        }

        private PendingMooringState<MooringStateMsg> ClientState(ushort index)
        {
            if (!_clientStates.TryGetValue(index, out var state))
                _clientStates[index] = state = new PendingMooringState<MooringStateMsg>();
            return state;
        }

        private void ApplyClientState(ushort index, PendingMooringState<MooringStateMsg> state)
        {
            var rope = ResolveRope(index);
            if (rope == null) return;
            bool held = IsLocallyHeld(rope) || CarryPending(index) || HasPendingThrow(index) || _pendingLength.ContainsKey(index);
            state.TryApply(held, _applyClientMsg);
        }

        private bool Apply(ushort index, MooringKind kind, Vector3 dockReal, float lengthSq, string tag, bool applyMoorLength = true, bool recordInteraction = true, string dockId = "")
        {
            var rope = ResolveRope(index);
            if (rope == null)
            {
                if (kind == MooringKind.Moor)
                {
                    if (_missingApplyDock.Add(index) && SessionGateway.DrivesRemoteBoat(_boatId) && _missingApplyDock.Count == 1)
                        _nextClientDockRetry = Time.unscaledTime + DockRetrySeconds;
                    return false;
                }
                return true;
            }

            bool changed = false;
            _applying = true;
            try
            {
                if (kind == MooringKind.Unmoor)
                {
                    if (SessionGateway.SimulatesBoat(_boatId) && rope.IsMoored()) CancelInitialMooring();
                    _missingApplyDock.Remove(index);
                    _remoteTargetLengthSq.Remove(index);
                    if (rope.IsMoored())
                    {
                        rope.Unmoor();
                        rope.ResetRopePos();   // Unmoor only reparents; return the rope to the deck so it doesn't float
                        changed = true;
                    }
                }
                else if (kind == MooringKind.Moor)
                {
                    var dock = FindDock(dockId, dockReal);
                    if (dock == null || dock.spring == null)
                    {
                        if (_missingApplyDock.Add(index))
                        {
                            if (SessionGateway.DrivesRemoteBoat(_boatId) && _missingApplyDock.Count == 1)
                                _nextClientDockRetry = Time.unscaledTime + DockRetrySeconds;
                            Plugin.Logger.LogWarning("[MooringSync] cannot apply Moor boat=" + _boatId +
                                " rope #" + index + " dockReal=" + dockReal + ": no loaded dock within 3 m" +
                                "; target deferred, dockId=" + dockId);
                        }
                        return false;
                    }
                    // The native throw hook is build-specific. Applying a network
                    // link must respect the spring's actual owner on every build.
                    if (rope.GetBoatRigidbody() == null || rope.GetBoatRigidbody() != BoatSync.FindBody(_boundBoat))
                        return false;
                    if (!MooringCarryPatches.DockAvailable(dock, rope))
                    {
                        // Reject a competing request, even if it is our own other rope.
                        // A replica need not lose its existing link while waiting for the authoritative fix.
                        if (SessionGateway.SimulatesBoat(_boatId)) return true;
                        if (_missingApplyDock.Add(index)) _nextClientDockRetry = Time.unscaledTime + DockRetrySeconds;
                        return false;
                    }
                    _missingApplyDock.Remove(index);
                    bool wasMoored = rope.IsMoored();
                    if (wasMoored && (DockFor(rope) != dock || dock.spring.connectedBody == null))
                    {
                        rope.Unmoor();
                        wasMoored = false;
                    }
                    if (rope.held == null)
                    {
                        if (rope.gameObject.layer == 2) rope.gameObject.layer = 0;
                        var ropeCol = rope.GetComponent<Collider>();
                        if (ropeCol != null) ropeCol.enabled = true;
                    }
                    if (!rope.IsMoored())
                    {
                        if (ItemComponents.Read<bool>(rope, "throwing")) StopRopeMotion(rope);
                        rope.MoorTo(dock);
                        if (!rope.IsMoored() || GetMooredSpring(rope) != dock.spring ||
                            dock.spring.connectedBody != rope.GetBoatRigidbody()) return false;
                        changed = true;
                    }
                    else if (wasMoored && SessionGateway.SimulatesBoat(_boatId))
                    {
                        MooringSpringRebinder.RebindSpringJoint(dock.spring, rope.GetBoatRigidbody());
                    }
                    // Moor requests run vanilla's distance calculation; host states restore its result.
                    if (applyMoorLength)
                    {
                        if (wasMoored && SessionGateway.DrivesRemoteBoat(_boatId))
                        {
                            changed |= !_remoteTargetLengthSq.TryGetValue(index, out float prevTarget)
                                ? !rope.currentRopeLengthSquared.Equals(lengthSq) : !prevTarget.Equals(lengthSq);
                            _remoteTargetLengthSq[index] = lengthSq;
                        }
                        else
                        {
                            _remoteTargetLengthSq.Remove(index);
                            changed |= !rope.currentRopeLengthSquared.Equals(lengthSq);
                            ApplyLength(rope, lengthSq);
                        }
                    }
                }
                else // Length — set the authoritative rope length + spring distance (only while moored)
                {
                    _missingApplyDock.Remove(index);
                    if (rope.IsMoored())
                    {
                        if (SessionGateway.DrivesRemoteBoat(_boatId))
                        {
                            changed = !_remoteTargetLengthSq.TryGetValue(index, out float prevTarget)
                                ? !rope.currentRopeLengthSquared.Equals(lengthSq) : !prevTarget.Equals(lengthSq);
                            _remoteTargetLengthSq[index] = lengthSq;
                        }
                        else
                        {
                            _remoteTargetLengthSq.Remove(index);
                            changed = !rope.currentRopeLengthSquared.Equals(lengthSq);
                            ApplyLength(rope, lengthSq);
                        }
                    }
                }
            }
            catch (Exception e)
            {
                _missingApplyDock.Remove(index);
                Plugin.Logger.LogWarning("[MooringSync] Apply " + kind + " boat=" + _boatId + " #" + index + ": " + e.Message);
                return true; // Exceptions are reported, not retried every frame.
            }
            finally { _applying = false; }

            if (changed && recordInteraction)
            {
                Remember(tag + " " + kind + " #" + index);
                Plugin.Logger.LogInfo("[MooringSync] Applied " + kind + " boat=" + _boatId + " rope #" + index);
            }
            return true;
        }

        // Bind lazily so older game assemblies never need to resolve LoadLength.
        private static Action<PickupableBoatMooringRope, float> _loadLength;

        private static void ApplyLength(PickupableBoatMooringRope rope, float lengthSq)
        {
            if (float.IsNaN(lengthSq) || float.IsInfinity(lengthSq)) return;
            var spring = GetMooredSpring(rope);
            // A delayed length message can outlive the spring's previous owner.
            if (spring == null || spring.connectedBody == null || spring.connectedBody != rope.GetBoatRigidbody()) return;
            float length = Mathf.Sqrt(Mathf.Max(0f, lengthSq));
            if (Runtime.NativeSailwindBuild.SavesMooringLength)
            {
                // In 1.0.6 Update recalculates the spring unless LoadLength also sets
                // lengthKnown and the linear save value after MoorTo.
                if (_loadLength == null)
                    _loadLength = (Action<PickupableBoatMooringRope, float>)Delegate.CreateDelegate(
                        typeof(Action<PickupableBoatMooringRope, float>),
                        typeof(PickupableBoatMooringRope).GetMethod("LoadLength", new[] { typeof(float) }));
                _loadLength(rope, length);
                return;
            }
            rope.currentRopeLengthSquared = lengthSq;
            spring.maxDistance = length;
        }

        // Helpers

        // mooredToSpring is private — reach it reflectively to set the spring's max distance.
        private static System.Reflection.FieldInfo _fLengthAdjuster;
        private static bool _warnedLengthAdjuster;
        private static bool IsLocallyHeld(PickupableBoatMooringRope rope)
        {
            if (rope.held != null) return true;
            try
            {
                if (_fLengthAdjuster == null)
                    _fLengthAdjuster = typeof(PickupableBoatMooringRope).GetField("lengthAdjuster",
                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                if (_fLengthAdjuster == null) throw new MissingFieldException("PickupableBoatMooringRope.lengthAdjuster");
                var adjuster = _fLengthAdjuster.GetValue(rope) as PickupableItem;
                return adjuster != null && adjuster.held != null;
            }
            catch (Exception e)
            {
                if (!_warnedLengthAdjuster)
                {
                    _warnedLengthAdjuster = true;
                    Plugin.Logger.LogWarning("[MooringSync] Не удалось определить удержание катушки швартова: " + e.Message);
                }
                return false;
            }
        }

        private static GPButtonDockMooring DockFor(PickupableBoatMooringRope rope)
        {
            if (rope == null || !rope.IsMoored()) return null;
            var spring = GetMooredSpring(rope);
            if (spring != null)
            {
                // GPButtonDockMooring.Awake takes its spring from its own GameObject. Game 0.40.1
                // parents a moored rope to Refs.shiftingWorld, so the spring is the only link left.
                // The map goes first: it holds only docks GetComponent would miss or get wrong
                // (two buttons sharing one spring), recorded from MoorTo itself.
                if (_dockBySpring.TryGetValue(spring, out var known) && known != null && known.spring == spring) return known;
                var own = spring.GetComponent<GPButtonDockMooring>();
                if (own != null && own.spring == spring) return own;
            }
            // Game 0.40 parented a moored rope to the dock's spring.
            var dock = rope.GetComponentInParent<GPButtonDockMooring>();
            if (dock != null && (spring == null || dock.spring == spring)) return dock;
            // Last resort for a spring that is not on its button (a dock added by another mod).
            // The result is remembered, so the host's once-a-second pass searches the scene once.
            if (spring != null)
                foreach (var candidate in UnityEngine.Object.FindObjectsOfType<GPButtonDockMooring>())
                    if (candidate.spring == spring) { _dockBySpring[spring] = candidate; return candidate; }
            return null;
        }

        // Docks whose spring is not on their own GameObject, learned from MoorTo or a scene search.
        private static readonly Dictionary<SpringJoint, GPButtonDockMooring> _dockBySpring =
            new Dictionary<SpringJoint, GPButtonDockMooring>();

        internal static void RememberDock(GPButtonDockMooring dock)
        {
            if (dock == null || dock.spring == null) return;
            if (dock.spring.GetComponent<GPButtonDockMooring>() == dock) return;   // found without the map
            _dockBySpring[dock.spring] = dock;
        }

        private static System.Reflection.FieldInfo _fSpring;
        private static bool _warnedSpring;
        internal static SpringJoint GetMooredSpring(PickupableBoatMooringRope rope)
        {
            try
            {
                if (_fSpring == null)
                    _fSpring = typeof(PickupableBoatMooringRope).GetField("mooredToSpring",
                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                if (_fSpring == null) throw new MissingFieldException("PickupableBoatMooringRope.mooredToSpring");
                return _fSpring.GetValue(rope) as SpringJoint;
            }
            catch (Exception e)
            {
                if (!_warnedSpring)
                {
                    _warnedSpring = true;
                    Plugin.Logger.LogWarning("[MooringSync] Не удалось прочитать пружину швартова (mooredToSpring): " + e.Message +
                        ". Причал будет искаться по сцене, смена причала при той же длине не передаётся.");
                }
                return null;
            }
        }

        private int IndexOf(PickupableBoatMooringRope rope)
        {
            if (rope == null) return -1;
            if (_ropeIndex.Count == 0) RebuildIndex();
            if (_ropeIndex.TryGetValue(rope, out int i)) return i;
            return -1;
        }

        private void RefetchBoat()
        {
            Transform boat = _boundBoat;
            if (boat != null)
            {
                _bm = boat.GetComponentInChildren<BoatMooringRopes>(true);
                if (_bm == null) _bm = BoatSync.ResolveSaveableBody(boat).GetComponent<BoatMooringRopes>();
                if (_bm == null) _bm = boat.GetComponentInParent<BoatMooringRopes>();
                RebuildIndex();
            }
        }

        private static GPButtonDockMooring FindDockNear(Vector3 real, GPButtonDockMooring[] docks = null)
        {
            if (!CoordSpace.Ready) return null;
            if (docks == null) docks = UnityEngine.Object.FindObjectsOfType<GPButtonDockMooring>();
            Vector3 local = CoordSpace.RealToLocal(real);
            GPButtonDockMooring best = null;
            float bestSqr = 9f;   // within 3 m
            for (int i = 0; i < docks.Length; i++)
            {
                var d = docks[i];
                if (d == null) continue;
                float sqr = (d.transform.position - local).sqrMagnitude;
                if (sqr < bestSqr) { bestSqr = sqr; best = d; }
            }
            return best;
        }

        private void Remember(string text)
        {
            _lastAction = text;
            _lastActionTick = _clock.ServerTick;
        }

        // Hull rebuilds keep their recovery ledger. A sale, storage or relocation
        // retires the old links even when the Unity object is already gone.
        internal void RetireVessel(ushort boat)
        {
            _fleet?.Invalidate(boat);
            _recoveries.Remove(boat);
            ForgetIncomingMoorings(boat);
        }

        public void InvalidateHull(ushort boat)
        {
            if (_fleet != null)
            {
                _fleet.Invalidate(boat);
                return;
            }
            if (_boatId == boat) Clear();
        }

        public void Clear()
        {
            if (_fleet != null) { _dockBySpring.Clear(); MooringPatches.ClearIntents(); _fleet.Clear(); _recoveries.Clear(); return; }
            InvalidateNativeThrowScope();
            _cachedBoat = null;
            _bm = null;
            _nextRopeSearch = 0f;
            _ropeIndex.Clear();
            _ropeSent.Clear();
            _resyncAsked = false;
            _clientStates.Clear();
            _missingApplyDock.Clear();
            _missingSendDock.Clear();
            _nextClientDockRetry = 0f;
            _nextDockRetry = 0f;
            _nextHandoverRetry = 0f;
            _dockRetryScratch.Clear();
            _snapshotTimer = 0f;
            _applying = false;
            _lastAction = "—";
            _lastActionTick = 0L;
            _suppressLocalUntil = 0f;
            _pendingLength.Clear();
            _nextLengthSendAt.Clear();
            _lengthFlushScratch.Clear();
            _remoteTargetLengthSq.Clear();
            ClearPendingThrows();
            _nativeThrowCancels.Clear();
            _nativeThrowCancelDone.Clear();
            ClearCarry(); _dockRequests.Clear(); _handoverRetryScratch.Clear();
            _pendingInitialMooringDeadline = 0f;
            _nextInitialMooringRetry = 0f;
            ReleaseMooringKinematicHold();
        }
    }

    /// <summary>Capture changed results and preserve the input origin of delayed dock throws.</summary>
    public static class MooringPatches
    {
        private static readonly HashSet<PickupableBoatMooringRope> _dropIntents = new HashSet<PickupableBoatMooringRope>();
        internal static void ClearIntents() => _dropIntents.Clear();
        internal static bool HasDropIntent(PickupableBoatMooringRope rope)
            => rope != null && _dropIntents.Contains(rope);
        internal static void MarkDrop(PickupableBoatMooringRope rope)
        {
            if (rope != null && InteractionContext.HasInput && !InteractionContext.Suppressed) _dropIntents.Add(rope);
        }
        internal static void ForgetPickup(PickupableBoatMooringRope rope)
        { if (rope != null) _dropIntents.Remove(rope); }
        public static void Apply(Harmony harmony)
        {
            MooringCarryPatches.Apply(harmony);
            var hooks = new SailwindCoop.Runtime.PatchHookCatalog();
            Install(harmony, hooks, "Unmoor", Type.EmptyTypes, nameof(PreState), nameof(PostUnmoor));
            MooringCarryPatches.NativeMoorToBound = Install(harmony, hooks, "MoorTo", new[] { typeof(GPButtonDockMooring) },
                nameof(PreMoorTo), nameof(PostMoorTo));
            Install(harmony, hooks, "ChangeRopeLength", new[] { typeof(float) }, nameof(PreState), nameof(PostChangeLength));
            SailwindCoop.Runtime.PatchHealth.Report("Mooring", hooks);
            Plugin.Logger.LogInfo("[MooringPatches] " + hooks.Detail);
        }
        private static bool Install(Harmony harmony, SailwindCoop.Runtime.PatchHookCatalog hooks,
            string name, Type[] args, string prefix, string postfix)
            => hooks.Install(typeof(PickupableBoatMooringRope), name, args, m => harmony.Patch(m,
                prefix: Callback(prefix), postfix: postfix == null ? null : Callback(postfix)));
        private static HarmonyMethod Callback(string name) => new HarmonyMethod(typeof(MooringPatches).GetMethod(name,
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static));
        private static void Report(Exception e) { try { Plugin.Logger?.LogWarning("[MooringPatches] " + e); } catch { } }
        // Spring, not parent: game 0.40.1 parents every moored rope to Refs.shiftingWorld.
        private struct RopeBefore { internal bool Captured, Moored; internal SpringJoint Spring; internal float Length; }
        private static void PreState(PickupableBoatMooringRope __instance, out RopeBefore __state)
        {
            var state = new RopeBefore();
            SailwindCoop.Runtime.PatchGuard.Run(() => {
                if (__instance == null) return;
                state.Captured = true; state.Moored = __instance.IsMoored();
                state.Spring = MooringSync.GetMooredSpring(__instance); state.Length = __instance.currentRopeLengthSquared;
            }, Report);
            __state = state;
        }
        private static bool PreMoorTo(PickupableBoatMooringRope __instance, GPButtonDockMooring __0, out RopeBefore __state)
        {
            __state = default;
            try
            {
                if (!NativeMooringThrowFence.AllowsMoor(__instance, __0) ||
                    (MooringCarryPatches.UsesVerifiedNativeThrow && SessionGateway.IsDedicatedPlaying &&
                        (!MooringCarryPatches.DockAvailable(__0, __instance) ||
                            (__instance.IsMoored() && MooringSync.GetMooredSpring(__instance) != __0.spring)))) return false;
            }
            catch (Exception e)
            {
                Report(e);
                return !SessionGateway.IsDedicatedPlaying;
            }
            PreState(__instance, out __state);
            return true;
        }

        private static void PostUnmoor(PickupableBoatMooringRope __instance, RopeBefore __state)
            => SailwindCoop.Runtime.PatchGuard.Run(() => {
                if (__instance == null || !__state.Captured || !__state.Moored || __instance.IsMoored()) return;
                _dropIntents.Remove(__instance);
                MooringSync.Instance?.NotifyLocalUnmoor(__instance);
            }, Report);
        private static void PostMoorTo(PickupableBoatMooringRope __instance, GPButtonDockMooring mooring, RopeBefore __state)
            => SailwindCoop.Runtime.PatchGuard.Run(() => {
                if (__instance == null || !__state.Captured || !__instance.IsMoored() ||
                    (__state.Moored && __state.Spring == MooringSync.GetMooredSpring(__instance) &&
                     __state.Length.Equals(__instance.currentRopeLengthSquared))) return;
                MooringSync.RememberDock(mooring);
                if (_dropIntents.Remove(__instance))
                {
                    using (InteractionContext.Begin(InteractionSource.LocalInput))
                        MooringSync.Instance?.NotifyLocalMoor(__instance, mooring);
                }
                else MooringSync.Instance?.NotifyLocalMoor(__instance, mooring);
            }, Report);
        private static void PostChangeLength(PickupableBoatMooringRope __instance, RopeBefore __state)
            => SailwindCoop.Runtime.PatchGuard.Run(() => {
                // The original returns false even when it changed the length to zero.
                if (__instance != null && __state.Captured && !__state.Length.Equals(__instance.currentRopeLengthSquared))
                    MooringSync.Instance?.NotifyLocalLength(__instance);
            }, Report);
    }
}
