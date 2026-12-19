using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Forwards discrete boat button presses to the host. A <see cref="ControlEventMsg"/> identifies the button
    /// by its index in the boat hierarchy. The host replays the handler and publishes the resulting state.
    /// Continuous winch and wheel adjustments travel through <see cref="ControlsSync"/>. Replaying a primary grab
    /// or pickup would take over the host’s pointer. Alternate actions such as quick release can be forwarded.
    /// </summary>
    public sealed class InteractionSync
    {
        public static InteractionSync Instance { get; private set; }

        private readonly Transform _boundBoat;
        private readonly ushort _boatId = BoatLocator.NoBoat;
        private uint _layoutHash;
        private readonly BoatContexts<InteractionSync> _fleet;
        private readonly HatchPreview _hatchPreview;

        private readonly CoopNet _net;

        private Transform _cachedBoat;
        private GoPointerButton[] _buttons = Array.Empty<GoPointerButton>();
        private readonly Dictionary<GoPointerButton, int> _index = new Dictionary<GoPointerButton, int>();
        private readonly Dictionary<GPButtonTrapdoor, DeferredToggle> _hatchTargets = new Dictionary<GPButtonTrapdoor, DeferredToggle>();
        private bool _sentInitialHatches;
        private sealed class QueuedHatchState
        {
            public uint LayoutHash;
            public readonly DeferredToggle Target = new DeferredToggle();
        }
        private readonly Dictionary<ushort, Dictionary<ushort, QueuedHatchState>> _pendingHatches
            = new Dictionary<ushort, Dictionary<ushort, QueuedHatchState>>();

        private GoPointer _hostPointer;
        private bool _replaying;          // guard so the host's replay doesn't re-forward
        private GoPointer _gp;
        private DeckForceBatch _push;
        private ushort _pushIndex;
        private float _lastPushFixedTime;
        private readonly DeckForcePlayback _forces;
        private string _lastPush = "—";
        private long _lastPushTick;
        private const float PushHz = 20f;

        // Overlay diagnostics.
        private string _lastEvent = "—";
        private long _lastEventTick;
        public string LastEventText
        {
            get
            {

                if (_fleet != null) return _fleet.Describe(c => "boat " + c._boatId + ": " + c.LastEventText);
                if (_lastEventTick == 0) return "—";
                long age = _net.Clock.ServerTick - _lastEventTick;
                if (age < 0) age = 0;
                string push = "—";
                if (_lastPushTick != 0)
                {
                    long pushAge = _net.Clock.ServerTick - _lastPushTick;
                    if (pushAge < 0) pushAge = 0;
                    push = _lastPush + " " + pushAge + "ms";
                }
                return _lastEvent + " " + age + "ms" + " · push " + push;
            }
        }
        public int ButtonCount { get { if (_fleet == null) return _buttons.Length; int n = 0; foreach (var c in _fleet.Values) n += c.ButtonCount; return n; } }

        public InteractionSync(CoopNet net)
        {
            _net = net;
            Instance = this;
            _hatchPreview = new HatchPreview();
            _forces = new DeckForcePlayback();
            _fleet = new BoatContexts<InteractionSync>((boat, id) => new InteractionSync(net, boat, id), c => c.Clear(),
                SharedButtonsStamp);
        }

        private InteractionSync(CoopNet net, Transform boat, ushort id)
        {
            _net = net; _boundBoat = boat; _boatId = id;
            RefreshButtons();
        }

        /// <summary>
        /// True if this interaction must NOT run on the local machine: a connected client
        /// triggering a HOST-ONLY action (sleep/time, economy, missions, save). The Harmony
        /// prefix skips the original handler so the guest can't affect the host's world.
        /// </summary>
        public static bool ShouldBlockLocally(GoPointerButton btn)
        {
            var self = Instance;
            if (self == null || btn == null) return false;
            if (self._fleet != null)
                foreach (var existing in self._fleet.Existing) if (existing._replaying) return false;
            if (!SessionGateway.IsGameplayConnected(self._net)) return false;
            // GoPointer assigns clickedButton inside LateUpdate, then calls OnActivate
            // immediately. The outer input fence cannot see the new target yet.
            if (DedicatedBoatAccess.BlocksLocalHatch(btn)) return true;
            var context = self._fleet != null ? self.ForButton(btn) : self;
            if (context != null ? SessionGateway.SimulatesBoat(self._net, context._boatId) : SessionGateway.IsP2PHost(self._net)) return false;
            // The real hatch awaits the host; the click postfix starts a visual preview.
            // Harmony still runs the postfix when this prefix skips the original method.
            // A hatch outside the owned fleet has no host replay, so it stays a local toggle.
            if (btn is GPButtonTrapdoor) return context != null;
            if (InteractionPolicy.Classify(btn) != InteractPolicy.HostOnly) return false;

            self.Remember("block(host-only) '" + ButtonLabel(btn) + "'");
            return true;
        }

        /// <summary>
        /// Nobody pushes a boat with cargo in his arms (the game does not stop that); host and client
        /// follow the same rule, so a small item in the hand does not stop a push. Skipping the push
        /// control's ExtraFixedUpdate alone would freeze GPButtonBoatPushCol's collider enabled=true
        /// (when carrying cargo from dock onto the boat) and DockPushCol's layer on initialLayer (when
        /// near a pier), making GoPointer target "Push" instead of dropping the cargo on deck.
        /// Suppress raycast targeting while holding cargo; vanilla ExtraFixedUpdate self-heals
        /// GPButtonBoatPushCol.col and DockPushCol.layer immediately once cargo is dropped, and
        /// _suppressedSailPushCols restores GPButtonSailPusher colliders.
        /// </summary>
        private static GoPointerButton _lastBlockedPushBtn;
        private static AccessTools.FieldRef<GPButtonBoatPushCol, Collider> _refBoatPushCol;
        private static bool _boatPushColChecked;
        private static readonly HashSet<Collider> _suppressedSailPushCols = new HashSet<Collider>();

        private static void RestoreSuppressedSailPushers()
        {
            if (_suppressedSailPushCols.Count == 0) return;
            foreach (var col in _suppressedSailPushCols)
            {
                if (col != null) col.enabled = true;
            }
            _suppressedSailPushCols.Clear();
        }

        private static void SuppressPushButtonTarget(GoPointerButton btn)
        {
            if (btn is GPButtonBoatPushCol boatPush)
            {
                if (!_boatPushColChecked)
                {
                    _boatPushColChecked = true;
                    try { _refBoatPushCol = AccessTools.FieldRefAccess<GPButtonBoatPushCol, Collider>("col"); }
                    catch { _refBoatPushCol = null; }
                }
                var col = _refBoatPushCol != null ? _refBoatPushCol(boatPush) : boatPush.GetComponent<Collider>();
                if (col != null && col.enabled) col.enabled = false;
            }
            else if (btn is DockPushCol)
            {
                // Keep the stone pier collider solid for walking; layer 2 (IgnoreRaycast) matches
                // vanilla DockPushCol ashore and prevents GoPointer from targeting it over cargo drop.
                if (btn.gameObject.layer != 2) btn.gameObject.layer = 2;
            }
            else if (btn is GPButtonSailPusher)
            {
                var col = btn.GetComponent<Collider>();
                if (col != null && col.enabled)
                {
                    col.enabled = false;
                    _suppressedSailPushCols.Add(col);
                }
            }
            if (btn.IsLookedAt() || btn.IsCliked())
                btn.ForceUnlook();
        }

        public static bool ShouldBlockPushWhileHolding(GoPointerButton btn)
        {
            var self = Instance;
            if (self == null || btn == null || !IsPushButton(btn)) return false;
            if (!SessionGateway.IsGameplayConnected(self._net))
            {
                RestoreSuppressedSailPushers();
                return false;
            }
            if (!(self.HeldItem() is ShipItem item) || item == null || !ItemSync.IsCargo(item))
            {
                if (ReferenceEquals(_lastBlockedPushBtn, btn)) _lastBlockedPushBtn = null;
                RestoreSuppressedSailPushers();
                return false;
            }

            SuppressPushButtonTarget(btn);
            if (!ReferenceEquals(btn, _lastBlockedPushBtn))
            {
                _lastBlockedPushBtn = btn;
                self.RememberPush("block held '" + ButtonLabel(btn) + "'");
            }
            return true;
        }

        // Boat binding (both roles need a consistent button index)

        public void Tick(float dt)
        {
            if (_fleet != null)
            {
                foreach (var c in _fleet.Values)
                {
                    ApplyQueuedHatches(c);
                    c.Tick(dt);
                }
                _hatchPreview.Tick();
                return;
            }
            if (!SessionGateway.IsConnected(_net)) return;
            RefreshButtons();
            if (SessionGateway.DrivesRemoteBoat(_net, _boatId)) ApplyHatchTargets();
            else if (SessionGateway.SimulatesBoat(_net, _boatId) && !_sentInitialHatches)
            {
                SendInitialHatches();
                _sentInitialHatches = true;
            }
            if (SessionGateway.DrivesRemoteBoat(_net, _boatId) && _push.Seconds > 0f &&
                Time.fixedTime - _lastPushFixedTime >= 2f * Time.fixedDeltaTime - 0.0001f) FlushPush();
        }

        private static readonly List<GoPointerButton> _stampScan = new List<GoPointerButton>(32);

        private static long SharedButtonsStamp(Transform boat)
        {
            _stampScan.Clear();
            boat.GetComponentsInChildren(true, _stampScan);
            long s = BoatLayout.BeginStamp();
            for (int i = 0; i < _stampScan.Count; i++)
            {
                var button = _stampScan[i];
                if (button != null && InteractionPolicy.Classify(button) == InteractPolicy.Shared &&
                    !(button is PickupableBoatMooringRope) && !InteractionPolicy.IsSleepInput(button))
                    BoatLayout.AddStamp(ref s, button);
            }
            _stampScan.Clear();
            return s;
        }

        private static GoPointerButton[] SharedButtons(Transform boat)
        {
            var list = new List<GoPointerButton>();
            foreach (var button in boat.GetComponentsInChildren<GoPointerButton>(true))
                if (button != null && InteractionPolicy.Classify(button) == InteractPolicy.Shared &&
                    !(button is PickupableBoatMooringRope) && !InteractionPolicy.IsSleepInput(button)) list.Add(button);
            return list.ToArray();
        }

        private InteractionSync ForButton(GoPointerButton btn)
        {
            if (btn == null) return null;
            foreach (var context in _fleet.Values) if (context._index.ContainsKey(btn)) return context;
            return null;
        }

        private void RefreshButtons()
        {
            Transform boat = _boundBoat;
            if (boat == _cachedBoat) return;

            _cachedBoat = boat;
            _index.Clear();
            if (boat == null)
            {
                _buttons = Array.Empty<GoPointerButton>();
                return;
            }

            _buttons = SharedButtons(boat);
            _layoutHash = BoatLayout.Hash(boat, _buttons);
            for (int i = 0; i < _buttons.Length; i++)
                if (_buttons[i] != null) _index[_buttons[i]] = i;

            Plugin.Logger.LogInfo("[InteractionSync] Boat changed: buttons=" + _buttons.Length +
                                  (boat != null ? " ('" + boat.name + "')" : ""));
        }

        // Client: a local interaction happened (called from the Harmony postfix)

        /// <summary>
        /// Forward the local player's discrete interaction to the host. No-op unless we're a
        /// connected client doing this for real (not while replaying a remote event).
        /// </summary>
        public void NotifyLocalInteract(GoPointerButton btn, InteractKind kind)
        {
            if (InteractionPolicy.IsSleepInput(btn)) return;
            if (InteractionContext.Suppressed) return;
            if (_fleet != null) { ForButton(btn)?.NotifyLocalInteract(btn, kind); return; }
            if (_replaying || !InteractionContext.HasInput) return;
            if (!SessionGateway.IsGameplayConnected(_net)) return;
            if (btn == null || DedicatedBoatAccess.BlocksLocalHatch(btn)) return;
            // The postfix can run when the prefix prevented the native click.
            if (InteractionPolicy.Classify(btn) != InteractPolicy.Shared) return;  // only SHARED is forwarded
            if (IsExcluded(btn, kind)) return;

            RefreshButtons();
            if (!_index.TryGetValue(btn, out int idx)) return;   // not a button on the shared boat

            if (btn is GPButtonTrapdoor hatch)
            {
                // Only the no-argument overload toggles a hatch. GoPointer also calls
                // the empty pointer overload during the same click; don't send it twice.
                if (kind != InteractKind.ActivateNoArg) return;
                if (SessionGateway.SimulatesBoat(_net, _boatId)) { SendHatchState(hatch, idx); return; }
                try { if (!Instance._hatchPreview.Begin(hatch)) return; }
                catch (Exception e) { Plugin.Logger.LogWarning("[HatchPreview] " + e.Message); }
            }

            SessionGateway.Send(_net, new ControlEventMsg { BoatIndex = _boatId, LayoutHash = _layoutHash, Index = (ushort)idx, Kind = kind },
                           LiteNetLib.DeliveryMethod.ReliableOrdered);
            Remember("out " + kind + " #" + idx + " '" + ButtonLabel(btn) + "'");
        }

        // Host: replay a client's interaction authoritatively

        public void OnControlEvent(ControlEventMsg msg, LiteNetLib.NetPeer fromPeer)
        {
            if (SessionGateway.IsDedicatedPlaying &&
                SessionGateway.SenderNetId(_net, fromPeer) == SessionGateway.LocalNetId(_net) &&
                SessionGateway.LocalNetId(_net) != 0u) return;
            if (_fleet != null)
            {
                if (!SessionGateway.SimulatesBoat(_net, msg.BoatIndex) && SessionGateway.IsFromServerOrHost(_net, fromPeer) && msg.Kind == InteractKind.HatchState)
                {
                    QueueHatchState(msg.BoatIndex, msg.LayoutHash, msg.Index, msg.HatchOpen, interaction: true);
                    return;
                }
                if (!GameState.playing || GameState.currentlyLoading) return;
                bool simulates = SessionGateway.SimulatesBoat(_net, msg.BoatIndex);
                if (simulates ? SessionGateway.SenderNetId(_net, fromPeer) == 0 : !SessionGateway.IsFromServerOrHost(_net, fromPeer)) return;
                var c = _fleet.Get(msg.BoatIndex);
                if (c != null && BoatLayout.Matches(msg.BoatIndex, msg.LayoutHash, c._layoutHash, "InteractionSync")) c.OnControlEvent(msg, fromPeer);
                return;
            }
            bool simChild = SessionGateway.SimulatesBoat(_net, _boatId);
            if (!simChild && !(SessionGateway.DrivesRemoteBoat(_net, _boatId) && SessionGateway.IsFromServerOrHost(_net, fromPeer))) return;
            RefreshButtons();

            int i = msg.Index;
            if (i < 0 || i >= _buttons.Length) return;
            var btn = _buttons[i];
            if (btn == null) return;
            if (btn is GPButtonTrapdoor hatch)
            {
                if (!simChild)
                {
                    if (msg.Kind != InteractKind.HatchState) return;
                    ReceiveHatchTarget((ushort)i, msg.HatchOpen, interaction: true);
                    return;
                }
                if (msg.Kind != InteractKind.ActivateNoArg) return;
                _replaying = true;
                try { hatch.OnActivate(); }
                catch (Exception e) { Plugin.Logger.LogWarning("[InteractionSync] Hatch request boat=" + _boatId + " index=" + i + ": " + e); }
                finally { _replaying = false; }
                // An in-motion or denied toggle returns the actual target instead of
                // pretending the request changed it.
                SendHatchState(hatch, i);
                return;
            }
            if (IsExcluded(btn, msg.Kind)) return;   // never replay something we'd never forward

            string method = msg.Kind == InteractKind.AltActivate ? "OnAltActivate" : "OnActivate";
            Remember("in " + msg.Kind + " #" + i + " '" + ButtonLabel(btn) + "'");

            try
            {
                Type[] args = msg.Kind == InteractKind.ActivateNoArg ? Type.EmptyTypes : new[] { typeof(GoPointer) };
                object[] invokeArgs = msg.Kind == InteractKind.ActivateNoArg ? null : new object[] { HostPointer() };
                var mi = btn.GetType().GetMethod(method,
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                    null, args, null);
                if (mi == null)
                {
                    Plugin.Logger.LogWarning("[InteractionSync] '" + btn.GetType().Name + "' missing " + method +
                                             (msg.Kind == InteractKind.ActivateNoArg ? "()" : "(GoPointer)"));
                    return;
                }
                _replaying = true;
                mi.Invoke(btn, invokeArgs);
                if (simChild)
                {
                    SessionGateway.RelayBubbleOrP2P(_net, msg, fromPeer, LiteNetLib.DeliveryMethod.ReliableOrdered);
                }
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[InteractionSync] Replay error " + method + " on '" +
                                         btn.GetType().Name + "': " + e.Message);
            }
            finally
            {
                _replaying = false;
            }
        }

        private void SendHatchState(GPButtonTrapdoor hatch, int index, LiteNetLib.NetPeer peer = null)
        {
            var state = new ControlEventMsg { BoatIndex = _boatId, LayoutHash = _layoutHash,
                Index = (ushort)index, Kind = InteractKind.HatchState, HatchOpen = hatch.IsOpen() };
            if (peer == null) SessionGateway.Send(_net, state, LiteNetLib.DeliveryMethod.ReliableOrdered);
            else peer.Send(state, LiteNetLib.DeliveryMethod.ReliableOrdered);
        }

        /// <summary>One baseline for a joining peer or newly bound hull; no interaction is invented.</summary>
        public void SendInitialHatches(LiteNetLib.NetPeer peer = null)
        {
            if (!SessionGateway.IsConnected(_net)) return;
            if (_fleet != null) { foreach (var c in _fleet.Values) c.SendInitialHatches(peer); return; }
            if (!SessionGateway.SimulatesBoat(_net, _boatId)) return;
            for (int i = 0; i < _buttons.Length; i++)
            {
                if (!(_buttons[i] is GPButtonTrapdoor hatch)) continue;
                var state = new HatchSnapshotMsg { BoatIndex = _boatId, LayoutHash = _layoutHash,
                    Index = (ushort)i, Open = hatch.IsOpen() };
                if (peer == null) SessionGateway.Send(_net, state, LiteNetLib.DeliveryMethod.ReliableOrdered);
                else peer.Send(state, LiteNetLib.DeliveryMethod.ReliableOrdered);
            }
        }

        public void OnHatchSnapshot(HatchSnapshotMsg msg, LiteNetLib.NetPeer fromPeer)
        {
            if (!SessionGateway.IsFromServerOrHost(_net, fromPeer) || SessionGateway.SimulatesBoat(_net, msg.BoatIndex)) return;
            QueueHatchState(msg.BoatIndex, msg.LayoutHash, msg.Index, msg.Open, interaction: false);
        }

        private void QueueHatchState(ushort boat, uint layout, ushort index, bool open, bool interaction)
        {
            if (!_pendingHatches.TryGetValue(boat, out var hatches))
                _pendingHatches[boat] = hatches = new Dictionary<ushort, QueuedHatchState>();
            if (!hatches.TryGetValue(index, out var state))
                hatches[index] = state = new QueuedHatchState();
            state.LayoutHash = layout;
            state.Target.Receive(open, interaction); // A baseline must not erase a queued real interaction.
        }

        private void ApplyQueuedHatches(InteractionSync context)
        {
            if (!_pendingHatches.TryGetValue(context._boatId, out var hatches)) return;
            foreach (var pair in hatches)
            {
                if (BoatLayout.Matches(context._boatId, pair.Value.LayoutHash, context._layoutHash, "InteractionSync"))
                    context.ReceiveHatchTarget(pair.Key, pair.Value.Target.Target, pair.Value.Target.HasInteraction);
            }
            _pendingHatches.Remove(context._boatId);
        }

        private void ReceiveHatchTarget(ushort index, bool open, bool interaction)
        {
            if (index >= _buttons.Length || !(_buttons[index] is GPButtonTrapdoor hatch)) return;
            if (!_hatchTargets.TryGetValue(hatch, out var target))
                _hatchTargets[hatch] = target = new DeferredToggle();
            target.Target = open;
            if (interaction)
            {
                Instance._hatchPreview.Receive(hatch, open);
                Remember("in hatch #" + index + " open=" + open);
            }
        }

        private void ApplyHatchTargets()
        {
            if (_hatchTargets.Count == 0) return;
            var done = new List<GPButtonTrapdoor>();
            _replaying = true;
            try
            {
                foreach (var pair in _hatchTargets)
                    if (pair.Key == null || pair.Value.TryApply(pair.Key.IsOpen, pair.Key.OnActivate))
                        done.Add(pair.Key);
            }
            finally { _replaying = false; }
            foreach (var hatch in done) _hatchTargets.Remove(hatch);
        }

        /// <summary>Host: apply one continuous push sample to the authoritative rigidbody.</summary>
        public void OnPushRequest(PushRequestMsg msg, LiteNetLib.NetPeer fromPeer)
        {
            if (_fleet != null)
            {
                if (!GameState.playing || GameState.currentlyLoading) return;
                if (!SessionGateway.SimulatesBoat(_net, msg.BoatIndex) || SessionGateway.SenderNetId(_net, fromPeer) == 0) return;
                var c = _fleet.Get(msg.BoatIndex);
                if (c != null && BoatLayout.Matches(msg.BoatIndex, msg.LayoutHash, c._layoutHash, "InteractionSync")) c.OnPushRequest(msg, fromPeer);
                return;
            }
            if (!SessionGateway.SimulatesBoat(_net, _boatId)) return;
            RefreshButtons();

            int i = msg.Index;
            // A dock push targets this hull directly: the guest's dock collider is trusted,
            // so the host does not need to find (or have loaded) a matching one.
            bool dockPush = msg.Index == ushort.MaxValue;
            GoPointerButton btn = null;
            if (!dockPush)
            {
                if (i >= _buttons.Length) return;
                btn = _buttons[i];
                if (btn == null || !IsPushButton(btn)) return;
            }

            Rigidbody body = dockPush || btn is DockPushCol
                ? (_boundBoat.GetComponent<Rigidbody>() ?? _boundBoat.GetComponentInParent<Rigidbody>())
                : PushTargetBody(btn);
            if (body == null) return;

            Instance._forces.Enqueue(SessionGateway.SenderNetId(_net, fromPeer), _boundBoat, body, msg);
            RememberPush("in #" + i + " '" + (dockPush ? "dock" : ButtonLabel(btn)) + "'");
        }

        internal void OnOarStroke(OarStrokeMsg msg, LiteNetLib.NetPeer peer)
        {
            if (!SessionGateway.SimulatesBoat(_net, msg.BoatIndex) || !GameState.playing || GameState.currentlyLoading) return;
            uint actor = SessionGateway.SenderNetId(_net, peer);
            if (actor == 0) return;
            var hull = BoatLocator.FindByIndex(msg.BoatIndex);
            if (hull == null) return;
            var oar = CoopBehaviour.Instance?.Items?.FindOar(msg.InstanceId, msg.PrefabIndex);
            if (oar == null) return;
            var body = BoatForceBody(hull);
            if (body != null) _forces.Enqueue(actor, hull, body, msg, oar);
        }

        internal void ApplyForces(float dt)
        {
            if (!SessionGateway.IsConnected(_net) || (!SessionGateway.IsP2PHost(_net) && !SessionGateway.IsBubbleLeader(_net)) || !GameState.playing || GameState.currentlyLoading) return;
            _forces.Apply(dt);
        }

        internal void ClearForceActor(uint actor) => _forces.RemoveActor(actor);

        internal static Rigidbody BoatForceBody(Transform hull)
            => hull != null ? hull.GetComponent<Rigidbody>() ?? hull.GetComponentInParent<Rigidbody>() : null;

        // Helpers

        /// <summary>
        /// Whether this interaction is handled elsewhere or is unsafe to replay host-side.
        /// Primary-click grabs of winch/wheel go through the value channel; primary-click pickups
        /// would put the item in the host's hands. Their alt action is still allowed.
        /// </summary>
        private static bool IsExcluded(GoPointerButton btn, InteractKind kind)
        {
            string method = kind == InteractKind.AltActivate ? "OnAltActivate" : "OnActivate";
            var args = kind == InteractKind.ActivateNoArg ? Type.EmptyTypes : new[] { typeof(GoPointer) };
            var effective = btn.GetType().GetMethod(method, args);
            if (effective == null || effective.DeclaringType == typeof(GoPointerButton)) return true;
            if (kind != InteractKind.Activate) return false;
            return btn is GPButtonRopeWinch
                || btn is GPButtonSteeringWheel
                || btn is BilgePump
                || btn is PickupableItem;
        }

        internal void CapturePush(GoPointerButton button, Rigidbody body, Vector3 force, Vector3 point)
        {
            if (!SessionGateway.IsGameplayConnected(_net) || !GameState.playing ||
                GameState.currentlyLoading || InteractionContext.Suppressed || force.sqrMagnitude == 0f) return;
            InteractionSync context;
            ushort index;
            if (button is DockPushCol)
            {
                if (!DedicatedBoatAccess.CanUseBoat(GameState.currentBoat, notify: false)) return;
                ushort boat = BoatLocator.IndexOf(GameState.currentBoat);
                if (boat == BoatLocator.NoBoat) return;
                context = _fleet.Get(boat);
                index = ushort.MaxValue;
            }
            else
            {
                if (!DedicatedBoatAccess.CanUseBoat(button, notify: false)) return;
                context = ForButton(button);
                if (context == null || !context._index.TryGetValue(button, out int found)) return;
                index = (ushort)found;
            }
            if (context == null || context._boundBoat == null || !SessionGateway.DrivesRemoteBoat(_net, context._boatId)) return;
            if (context._pushIndex != index) context.FlushPush();
            context._pushIndex = index;
            context._lastPushFixedTime = Time.fixedTime;
            DeckForcePlayback.Accumulate(ref context._push, context._boundBoat, body, force, point, Time.fixedDeltaTime);
            if (context._push.Seconds >= 1f / PushHz) context.FlushPush();
        }

        /// <summary>Client: a force another mod put on an owned boat's body itself (Economy Overhaul's
        /// pole bracing and fending). On a client that body is a kinematic copy and the force does
        /// nothing; it goes to the host like a dock push: the boat's own context, no button index.</summary>
        internal void CaptureBodyPush(Rigidbody body, Vector3 force, Vector3 point)
        {
            if (_fleet == null || body == null || !SessionGateway.IsGameplayConnected(_net) ||
                !GameState.playing || GameState.currentlyLoading || InteractionContext.Suppressed || force.sqrMagnitude == 0f) return;
            foreach (var context in _fleet.Values)
            {
                if (context._boundBoat == null || BoatForceBody(context._boundBoat) != body || !SessionGateway.DrivesRemoteBoat(_net, context._boatId)) continue;
                if (context._pushIndex != ushort.MaxValue) context.FlushPush();
                context._pushIndex = ushort.MaxValue;
                context._lastPushFixedTime = Time.fixedTime;
                DeckForcePlayback.Accumulate(ref context._push, context._boundBoat, body, force, point, Time.fixedDeltaTime);
                if (context._push.Seconds >= 1f / PushHz) context.FlushPush();
                return;
            }
        }

        private void FlushPush()
        {
            if (_push.Seconds <= 0f) return;
            var msg = new PushRequestMsg { BoatIndex = _boatId, LayoutHash = _layoutHash, Index = _pushIndex };
            _push.Write(msg);
            SessionGateway.Send(_net, msg, LiteNetLib.DeliveryMethod.ReliableOrdered);
            _push = default;
            RememberPush("out #" + _pushIndex);
        }

        private PickupableItem HeldItem()
        {
            try
            {
                var items = CoopBehaviour.Instance?.Items;
                if (items != null) return items.LocalHeldItem;
                var vrPointer = HelmVRCompat.HoldingPointer();
                if (vrPointer != null) return vrPointer.GetHeldItem();
                if (_gp == null) _gp = UnityEngine.Object.FindObjectOfType<GoPointer>();
                return _gp != null ? _gp.GetHeldItem() : null;
            }
            catch { return null; }
        }

        private GoPointer HostPointer()
        {
            if (_hostPointer == null) _hostPointer = UnityEngine.Object.FindObjectOfType<GoPointer>();
            return _hostPointer;
        }

        private static bool IsPushButton(GoPointerButton btn)
        {
            return btn is GPButtonBoatPushCol || btn is DockPushCol || btn is GPButtonSailPusher;
        }

        private static Rigidbody PushTargetBody(GoPointerButton btn)
        {
            if (btn == null) return null;
            if (btn is GPButtonSailPusher)
            {
                var body = GetField<Rigidbody>(btn, "body");
                return body != null ? body : btn.transform.parent != null ? btn.transform.parent.GetComponent<Rigidbody>() : null;
            }
            if (btn is GPButtonBoatPushCol)
            {
                Transform t = btn.transform;
                if (t.parent != null && t.parent.parent != null)
                {
                    var rb = t.parent.parent.GetComponent<Rigidbody>();
                    if (rb != null) return rb;
                    if (t.parent.parent.parent != null) return t.parent.parent.parent.GetComponent<Rigidbody>();
                }
                return null;
            }
            if (btn is DockPushCol)
            {
                return GameState.currentBoat != null && GameState.currentBoat.parent != null
                    ? GameState.currentBoat.parent.GetComponent<Rigidbody>()
                    : null;
            }
            return null;
        }

        private static T GetField<T>(object obj, string name) where T : class
        {
            try
            {
                var fi = obj.GetType().GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                return fi != null ? fi.GetValue(obj) as T : null;
            }
            catch { return null; }
        }

        private static string ButtonLabel(GoPointerButton btn)
        {
            if (btn == null) return "—";
            return string.IsNullOrEmpty(btn.lookText) ? btn.GetType().Name : btn.lookText;
        }

        private void Remember(string text)
        {
            _lastEvent = text;
            _lastEventTick = _net.Clock.ServerTick;
        }

        private void RememberPush(string text)
        {
            _lastPush = text;
            _lastPushTick = _net.Clock.ServerTick;
        }

        public void InvalidateHull(ushort id) { _forces?.RemoveBoat(id); _fleet?.Invalidate(id); }

        public void Clear()
        {
            _lastBlockedPushBtn = null;
            RestoreSuppressedSailPushers();
            if (_fleet != null) { _forces.Clear(); _fleet.Clear(); _pendingHatches.Clear(); _hatchPreview.Clear(); return; }
            foreach (var button in _buttons)
                if (button is GPButtonTrapdoor hatch) Instance._hatchPreview.Remove(hatch);
            _cachedBoat = null;
            _buttons = Array.Empty<GoPointerButton>();
            _index.Clear();
            _hostPointer = null;
            _hatchTargets.Clear();
            _sentInitialHatches = false;
            _replaying = false;
            _gp = null;
            _push = default;
            _lastPush = "—";
            _lastPushTick = 0L;
            _lastEvent = "—";
            _lastEventTick = 0L;
        }
    }

    /// <summary>
    /// Harmony postfixes that turn every local <see cref="GoPointerButton"/> press into a forwarded
    /// event. Patching is done across the base type and all overrides so subclassed handlers are
    /// caught too. We only hook the discrete single-shot handlers (Activate / AltActivate); the
    /// held/continuous paths are covered by <see cref="ControlsSync"/>.
    /// </summary>
    public static class InteractionPatches
    {
        public static void Apply(Harmony harmony)
        {
            var hooks = new PatchHookCatalog();
            PatchAll(harmony, hooks, "OnActivate", nameof(PostActivateNoArg), Type.EmptyTypes);
            PatchAll(harmony, hooks, "OnActivate", nameof(PostActivate));
            PatchAll(harmony, hooks, "OnAltActivate", nameof(PostAltActivate));
            // No-arg host-only handlers run BEFORE the empty pointer overload in GoPointer.
            // Prefix only: this entry must not invent an extra interaction event.
            foreach (var input in InteractionActionCatalog.HostOnlyInputs)
            {
                if (!InteractionPolicy.IsHostOnlyType(input.TypeName))
                    throw new InvalidOperationException("Host-only catalog/policy mismatch: " + input.TypeName);
                hooks.Install(typeof(GoPointerButton).Assembly.GetType(input.TypeName), input.Method,
                    Type.EmptyTypes, target => harmony.Patch(target, prefix: Callback(nameof(PreBlock))));
            }
            foreach (var type in new[] { typeof(GPButtonBoatPushCol), typeof(DockPushCol), typeof(GPButtonSailPusher) })
                hooks.Install(type, "ExtraFixedUpdate", Type.EmptyTypes,
                    target => harmony.Patch(target, prefix: Callback(nameof(PrePushFixedUpdate)), transpiler: Callback(nameof(CapturePushForces))));
            PatchHealth.Report("Interactions", hooks);
            Plugin.Logger.LogInfo("[InteractionPatches] role=initializing " + hooks.Detail);
        }

        private static HarmonyMethod Callback(string name)
        {
            var method = typeof(InteractionPatches).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic);
            if (method == null) throw new MissingMethodException(typeof(InteractionPatches).Name, name);
            return new HarmonyMethod(method);
        }

        private static void PatchAll(Harmony harmony, PatchHookCatalog hooks, string gameMethod,
            string postfixName, Type[] args = null)
        {
            if (args == null) args = new[] { typeof(GoPointer) };
            var postfix = Callback(postfixName);
            var prefix = Callback(nameof(PreBlock));
            foreach (var type in typeof(GoPointerButton).Assembly.GetTypes())
            {
                if (!typeof(GoPointerButton).IsAssignableFrom(type)) continue;
                var target = type.GetMethod(gameMethod, BindingFlags.Public | BindingFlags.NonPublic |
                    BindingFlags.Instance | BindingFlags.DeclaredOnly, null, args, null);
                if (target == null || target.IsAbstract) continue;
                hooks.Install(type, gameMethod, args,
                    method => harmony.Patch(method, prefix: prefix, postfix: postfix));
            }
        }

        // The first GoPointer parameter is __0 (its name varies across overrides).
        private static readonly CoopLog.Repeat[] Errors = new CoopLog.Repeat[7];
        private static void ReportPatch(int site, string name, GoPointerButton btn, Exception error)
        {
            Plugin.Logger?.ReportError("[InteractionPatches] " + name,
                "role=" + CoopBehaviour.Instance?.Net?.Role + " type=" +
                (ReferenceEquals(btn, null) ? "null" : btn.GetType().Name) + " reason=" + error,
                ref Errors[site]);
        }

        private static void PostActivateNoArg(GoPointerButton __instance)
            => PatchGuard.Run(() => InteractionSync.Instance?.NotifyLocalInteract(__instance, InteractKind.ActivateNoArg),
                e => ReportPatch(0, nameof(PostActivateNoArg), __instance, e));

        private static void PostActivate(GoPointerButton __instance)
            => PatchGuard.Run(() => InteractionSync.Instance?.NotifyLocalInteract(__instance, InteractKind.Activate),
                e => ReportPatch(1, nameof(PostActivate), __instance, e));

        private static void PostAltActivate(GoPointerButton __instance)
            => PatchGuard.Run(() => InteractionSync.Instance?.NotifyLocalInteract(__instance, InteractKind.AltActivate),
                e => ReportPatch(2, nameof(PostAltActivate), __instance, e));

        /// <summary>Block HOST-ONLY actions on the client: returning false skips the original handler.</summary>
        private static bool PreBlock(GoPointerButton __instance)
            => PatchGuard.Prefix(() => !InteractionSync.ShouldBlockLocally(__instance),
                e => ReportPatch(4, nameof(PreBlock), __instance, e));

        // Every physics step for every push collider: a plain try/catch, not PatchGuard (no closure).
        private static bool PrePushFixedUpdate(GoPointerButton __instance)
        {
            try { return !InteractionSync.ShouldBlockPushWhileHolding(__instance); }
            catch (Exception e) { PatchGuard.Fail(x => ReportPatch(5, nameof(PrePushFixedUpdate), __instance, x), e); return true; }
        }

        private static IEnumerable<CodeInstruction> CapturePushForces(IEnumerable<CodeInstruction> instructions)
        {
            var force = AccessTools.Method(typeof(Rigidbody), nameof(Rigidbody.AddForceAtPosition), new[] { typeof(Vector3), typeof(Vector3) });
            var forceWithMode = AccessTools.Method(typeof(Rigidbody), nameof(Rigidbody.AddForceAtPosition), new[] { typeof(Vector3), typeof(Vector3), typeof(ForceMode) });
            int calls = 0;
            foreach (var instruction in instructions)
            {
                bool withMode = instruction.Calls(forceWithMode);
                if (!withMode && !instruction.Calls(force)) { yield return instruction; continue; }
                var loadButton = new CodeInstruction(OpCodes.Ldarg_0);
                loadButton.labels.AddRange(instruction.labels);
                loadButton.blocks.AddRange(instruction.blocks);
                yield return loadButton;
                yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(InteractionPatches),
                    withMode ? nameof(ApplyPushWithMode) : nameof(ApplyPush)));
                calls++;
            }
            if (calls != 1) throw new InvalidOperationException("Expected one AddForceAtPosition in the push control, found " + calls);
        }

        private static void ApplyPush(Rigidbody body, Vector3 force, Vector3 point, GoPointerButton button)
            => ApplyPushWithMode(body, force, point, ForceMode.Force, button);

        private static void ApplyPushWithMode(Rigidbody body, Vector3 force, Vector3 point, ForceMode mode, GoPointerButton button)
        {
            body.AddForceAtPosition(force, point, mode);
            if (mode != ForceMode.Force) return;
            try { InteractionSync.Instance?.CapturePush(button, body, force, point); }
            catch (Exception e) { PatchGuard.Fail(x => ReportPatch(5, nameof(ApplyPushWithMode), button, x), e); }
        }

    }
}
