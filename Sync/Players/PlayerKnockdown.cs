using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// The local player knocked over by a thrown item. The machine of the player who is hit decides
    /// it: it sees the item fly into its own player (the pose of an item another player threw is the
    /// one every machine already gets), so nothing new goes over the wire. The fallen player becomes a
    /// capsule <see cref="Rigidbody"/> beside the character controller, in the controller's own frame
    /// (on a boat that is the static walk copy, where the deck does not move), and the controller is
    /// carried with it; the game's mirror puts the observer there. The camera is tilted with the body
    /// only for the frame being drawn. Space gets the player up. The others see the player
    /// lying through the <c>Lying</c> flag of <see cref="PlayerStateMsg"/>.
    /// </summary>
    public sealed class PlayerKnockdown
    {
        // Relative to the item's own frame (its boat, or the world): a mug that rides the deck of a
        // boat sailing past is not flying. Gravity alone makes no hit: a dropped item falls straight.
        private const float WatchMetres = 5f;
        private const float BodyRadius = .35f, ItemRadius = .2f, FeetBelow = .6f;
        private const float OwnReleaseSeconds = 2f, MinDownSeconds = 1f, ImmuneSeconds = 1.5f;
        private const float PushSpeed = 2.5f, TipSpeed = 3f, BodyMass = 70f, LostMetres = 4f, LieAngle = 45f;

        // Pos is where the item last moved to and Time when. A body the physics moves (every item on
        // the host) moves only on frames with a FixedUpdate, so a step is divided by the time it took,
        // not by the frame it shows up in. Seen is the last frame the item was near.
        private sealed class Track
        {
            public Transform Parent;
            public Vector3 Pos;
            public Transform Boat;
            public Vector3 BoatPos;
            public float Time;
            public int Seen;
            public KnockdownFlight.State Flight;
        }

        private static readonly FieldInfo ThrowPower = AccessTools.Field(typeof(GoPointer), "currentThrowPower");

        private readonly List<ShipItem> _loose = new List<ShipItem>();
        private readonly Dictionary<ShipItem, Track> _tracks = new Dictionary<ShipItem, Track>();
        private readonly List<ShipItem> _stale = new List<ShipItem>();
        private ShipItem _held, _released, _suppressedItem;
        private float _releasedUntil, _immuneUntil, _downAt, _suppressedUntil;
        private int _suppressedFrame = -1;
        private readonly HashSet<GoPointer> _releasedPointers = new HashSet<GoPointer>();
        private readonly Dictionary<GoPointer, ShipItem> _releaseAfterConsume = new Dictionary<GoPointer, ShipItem>();

        private GameObject _body;
        private PhysicMaterial _bodyMaterial;
        private Quaternion _bodyRot0;
        private Vector3 _startLocal, _placedLocal;

        private bool _hooked, _moved, _hasOriginOffset;
        private Vector3 _lastOriginOffset;
        private Camera _movedCamera;
        private Vector3 _savedPosition;
        private Quaternion _savedRotation;
        private CoopLog.Repeat _report;

        public bool Down => _body != null;

        public void Tick()
        {
            PutBack(_movedCamera);   // a camera that was culled and never drawn
            if (_body != null) { TickDown(); return; }
            if (_bodyMaterial != null) ReleaseBodyMaterial(); // body disappeared with its parent
            var coop = CoopBehaviour.Instance;
            Transform player = coop?.Players?.LocalPlayer;
            if (!SessionGateway.IsGameplayConnected() || !CoordSpace.Ready || !GameState.playing ||
                GameState.currentlyLoading || player == null || coop.Items == null)
            {
                _tracks.Clear(); _held = null; _hasOriginOffset = false;
                return;
            }
            Camera cam = coop.Players.PickRenderCamera();
            if (cam == null)
            {
                _tracks.Clear(); _held = null; _hasOriginOffset = false;
                return;
            }
            WatchOwnRelease(coop.Items);
            float dt = Time.deltaTime;
            if (dt <= 0f) return;   // a stopped world: nothing flies

            coop.Items.CollectLoose(_loose);
            if (_loose.Count == 0)
            {
                if (_tracks.Count > 0) _tracks.Clear();
                return;
            }
            int frame = Time.frameCount;
            float time = Time.time;
            Vector3 playerPos = player.position;
            Vector3 up = player.up;
            Vector3 low = playerPos - up * (FeetBelow - .2f), high = cam.transform.position;
            Transform playerBody = coop.Players.LocalPlayerBody;
            Transform playerBoat = playerBody != null ? FrameOf(playerBody.parent) : null;
            Vector3 originOffset = CoordSpace.RealToLocal(Vector3.zero);
            bool shifting = CoordSpace.ShiftingThisFrame ||
                (_hasOriginOffset && (originOffset - _lastOriginOffset).sqrMagnitude > 1e-10f);
            _lastOriginOffset = originOffset;
            _hasOriginOffset = true;
            bool canFall = time >= _immuneUntil && CanFall(coop);
            Vector3 hitVel = Vector3.zero, hitAt = Vector3.zero;
            bool hit = false;
            const float watchSqr = WatchMetres * WatchMetres;
            for (int i = 0; i < _loose.Count; i++)
            {
                var item = _loose[i];
                if (!ItemSync.IsLooseProjectileItem(item)) continue;
                Transform t = item.transform;
                Vector3 now = t.position;
                if ((now - playerPos).sqrMagnitude > watchSqr) continue;
                Transform parent = FrameOf(t.parent);
                Vector3 framed = parent != null ? t.localPosition : CoordSpace.LocalToReal(now);
                Transform boatFrame = playerBoat != null && !ReferenceEquals(parent, playerBoat) ? playerBoat : null;
                Vector3 boatPos = boatFrame != null ? boatFrame.InverseTransformPoint(now) : Vector3.zero;
                if (!_tracks.TryGetValue(item, out Track last))
                {
                    _tracks[item] = new Track
                    {
                        Parent = parent,
                        Pos = framed,
                        Boat = boatFrame,
                        BoatPos = boatPos,
                        Time = time,
                        Seen = frame,
                    };
                    continue;
                }
                if (shifting || last.Parent != parent || last.Boat != boatFrame || last.Seen != frame - 1)
                {
                    last.Parent = parent; last.Pos = framed; last.Boat = boatFrame; last.BoatPos = boatPos;
                    last.Time = time; last.Seen = frame; last.Flight.Reset();
                    continue;
                }
                float elapsed = time - last.Time;
                if ((framed - last.Pos).sqrMagnitude < 1e-8f || elapsed <= 0f)
                {
                    last.Seen = frame;   // no physics step this frame: the step is measured when it comes
                    if (elapsed > KnockdownFlight.MaxStepSeconds)
                    {
                        last.Time = time;
                        last.BoatPos = boatPos;
                        last.Flight.Reset();
                    }
                    continue;
                }
                // Where the item was, as its own frame stands now: the velocity is the item's own.
                Vector3 before = parent != null ? parent.TransformPoint(last.Pos) : CoordSpace.RealToLocal(last.Pos);
                Vector3 ownDisp = now - before;
                if (ownDisp.sqrMagnitude < 1e-8f)
                {
                    last.Seen = frame;
                    if (elapsed > KnockdownFlight.MaxStepSeconds)
                    {
                        last.Time = time;
                        last.BoatPos = boatPos;
                        last.Flight.Reset();
                    }
                    continue;
                }
                Vector3 boatBefore = boatFrame != null ? boatFrame.TransformPoint(last.BoatPos) : before;
                Vector3 boatDisp = boatFrame != null ? now - boatBefore : Vector3.zero;
                bool armed = KnockdownFlight.EvaluateStep(
                    ref last.Flight,
                    ownDisp.x, ownDisp.y, ownDisp.z,
                    boatFrame != null,
                    boatDisp.x, boatDisp.y, boatDisp.z,
                    up.x, up.y, up.z,
                    elapsed,
                    out float velX, out float velY, out float velZ);
                if (armed && canFall && !hit && !(ReferenceEquals(item, _released) && time < _releasedUntil) &&
                    !(ReferenceEquals(item, _suppressedItem) && (time < _suppressedUntil || frame == _suppressedFrame)))
                {
                    Vector3 vel = new Vector3(velX, velY, velZ);
                    Vector3 hitBefore = boatFrame != null ? boatBefore : before;
                    if (SegmentDistance(hitBefore, now, low, high, out Vector3 onBody) <= BodyRadius + ItemRadius)
                    {
                        hit = true; hitVel = vel; hitAt = onBody;
                        Plugin.Logger.LogInfo("[Knockdown] hit by '" + item.name + "' at " + vel.magnitude.ToString("F1") + " m/s");
                    }
                }
                last.Pos = framed; last.BoatPos = boatPos; last.Time = time; last.Seen = frame;
            }
            if ((frame & 31) == 0) Forget(frame);
            if (hit) Fall(player, up, hitVel, hitAt);
        }

        /// <summary>Temporarily prevents a tracked flying item from knocking the local player down during this frame's catch evaluation.</summary>
        internal void SuppressHitThisFrame(ShipItem item)
        {
            _suppressedItem = item;
            _suppressedFrame = Time.frameCount;
        }

        /// <summary>Temporarily prevents a tracked flying item from knocking the local player down while catching it.</summary>
        internal void SuppressHit(ShipItem item, float seconds)
        {
            _suppressedItem = item;
            _suppressedUntil = Time.time + Mathf.Max(0f, seconds);
        }

        /// <summary>Clears tracking and grants brief catch immunity after a mid-air catch succeeds.</summary>
        internal void NotifyCaught(ShipItem item)
        {
            if (item != null) _tracks.Remove(item);
            if (ReferenceEquals(_suppressedItem, item))
            {
                _suppressedItem = null;
                _suppressedUntil = 0f;
                _suppressedFrame = -1;
            }
            _immuneUntil = Mathf.Max(_immuneUntil, Time.time + 0.35f);
        }

        /// <summary>The session or the world is gone: get up where the body lies, and draw nothing more.</summary>
        public void Clear()
        {
            _releaseAfterConsume.Clear();
            if (_body != null) GetUp(place: true);
            else ReleaseBodyMaterial();
            _tracks.Clear(); _held = null; _released = null; _hasOriginOffset = false;
            _suppressedItem = null; _suppressedUntil = 0f; _suppressedFrame = -1;
            PutBack(_movedCamera);
            if (_hooked) { Camera.onPreCull -= Show; Camera.onPostRender -= PutBack; _hooked = false; }
        }

        /// <summary>The fallen player's head and the direction to the feet, in the render frame; false
        /// while the player stands or the body is not yet over.</summary>
        internal bool TryLying(out Vector3 head, out Vector3 feetDir)
        {
            head = feetDir = Vector3.zero;
            if (_body == null) return false;
            var players = CoopBehaviour.Instance?.Players;
            Transform player = players?.LocalPlayer;
            Camera cam = players?.PickRenderCamera();
            if (player == null || cam == null) return false;
            Quaternion frame = player.parent != null ? player.parent.rotation : Quaternion.identity;
            Vector3 bodyUp = frame * (_body.transform.localRotation * Vector3.up);
            if (Vector3.Angle(bodyUp, frame * Vector3.up) < LieAngle) return false;
            Quaternion tilt = Tilt(player);
            head = player.position + tilt * (cam.transform.position - player.position);
            feetDir = -bodyUp;
            return true;
        }

        private void WatchOwnRelease(ItemSync items)
        {
            ShipItem held = items.LocalHeldItem;
            if (_held != null && !ReferenceEquals(held, _held))
            {
                _released = _held;
                _releasedUntil = Time.time + OwnReleaseSeconds;
            }
            _held = held;
        }

        private void Forget(int frame)
        {
            if (_tracks.Count == 0) return;
            _stale.Clear();
            foreach (var kv in _tracks)
                if (kv.Key == null || kv.Value.Seen != frame) _stale.Add(kv.Key);
            foreach (var item in _stale) _tracks.Remove(item);
        }

        private static bool CanFall(CoopBehaviour coop)
        {
            if (Refs.charController == null) return false;
            // Control off: a shop, the map table, a bed, the host's pause. The game holds the player.
            if (!Refs.charController.enabled) return false;
            if (GameState.inBed != null || GameState.sleeping || GameState.inCursorMenu || BoatCamera.on) return false;
            if (PlayerSwimming.swimming) return false;
            if (SleepSync.Instance != null && SleepSync.Instance.ClientAsleep) return false;
            if (coop.HostPause != null && coop.HostPause.Frozen) return false;
            if (coop.Dice?.Input?.CloseUp != null && coop.Dice.Input.CloseUp.Active) return false;
            return true;
        }

        private void Fall(Transform player, Vector3 up, Vector3 vel, Vector3 hitAt)
        {
            try
            {
                Transform ctrl = Refs.charController.transform;
                CharacterController cc = Refs.charController;
                Transform walk = ctrl.parent;
                Refs.SetPlayerControl(false);

                _body = new GameObject("CoopKnockedBody") { layer = ctrl.gameObject.layer };
                Transform body = _body.transform;
                body.SetParent(walk, false);
                body.localPosition = ctrl.localPosition;
                body.localRotation = ctrl.localRotation;
                body.localScale = ctrl.localScale;
                var capsule = _body.AddComponent<CapsuleCollider>();
                capsule.center = cc.center; capsule.height = cc.height; capsule.radius = cc.radius; capsule.direction = 1;
                _bodyMaterial = new PhysicMaterial("CoopKnockedBody")
                {
                    dynamicFriction = .6f, staticFriction = .7f, bounciness = 0f,
                    frictionCombine = PhysicMaterialCombine.Average, bounceCombine = PhysicMaterialCombine.Minimum,
                };
                capsule.sharedMaterial = _bodyMaterial;
                // Unity refuses (and logs) an ignore pair with a switched-off collider; the controller itself is off.
                foreach (var own in ctrl.GetComponentsInChildren<Collider>())
                    if (own.enabled) Physics.IgnoreCollision(capsule, own);
                var rb = _body.AddComponent<Rigidbody>();
                rb.mass = BodyMass; rb.drag = .1f; rb.angularDrag = 1f;
                rb.interpolation = RigidbodyInterpolation.Interpolate;
                rb.collisionDetectionMode = CollisionDetectionMode.ContinuousDynamic;

                // From the render frame (where the item flew) to the controller's frame.
                Quaternion toWalk = Rot(walk) * Quaternion.Inverse(Rot(player.parent));
                Vector3 push = Vector3.ProjectOnPlane(vel, up).normalized;
                Vector3 pushWalk = toWalk * push, upWalk = toWalk * up;
                Vector3 atWalk = body.position + toWalk * (hitAt - player.position);
                rb.AddForceAtPosition(pushWalk * PushSpeed * BodyMass, atWalk, ForceMode.Impulse);
                rb.AddTorque(Vector3.Cross(upWalk, pushWalk) * TipSpeed, ForceMode.VelocityChange);

                _bodyRot0 = body.localRotation;
                _startLocal = _placedLocal = ctrl.localPosition;
                _downAt = Time.time;
                _tracks.Clear();
                _releasedPointers.Clear();
                if (!_hooked) { Camera.onPreCull += Show; Camera.onPostRender += PutBack; _hooked = true; }
                Plugin.Logger.LogInfo("[Knockdown] down; Space gets up");
            }
            catch (Exception e)
            {
                Plugin.Logger.ReportError("[Knockdown] could not knock the player down", e.Message, ref _report);
                if (_body != null) GetUp(place: false);
            }
        }

        private void TickDown()
        {
            try
            {
                Transform ctrl = Refs.charController != null ? Refs.charController.transform : null;
                Transform body = _body.transform;
                if (ctrl == null || ctrl.parent != body.parent || (ctrl.localPosition - _placedLocal).sqrMagnitude > .01f)
                {
                    // The game moved the player itself (a teleport, a recovery, getting off a boat): it wins.
                    GetUp(place: false);
                    return;
                }
                if (CoopBehaviour.Instance?.HostPause?.Frozen == true) return;
                if (!SessionGateway.IsConnected() || !GameState.playing || GameState.currentlyLoading || Held())
                {
                    GetUp(place: true);
                    return;
                }
                if (Vector3.Dot(_startLocal - body.localPosition, Vector3.up) > LostMetres)
                {
                    // Off the edge of the walk copy: nothing below to land on.
                    body.localPosition = _startLocal;
                    GetUp(place: true);
                    return;
                }
                // Something else gave control back (the host's pause ended): the body still holds it.
                if (Refs.charController.enabled) Refs.SetPlayerControl(false);
                ctrl.localPosition = _placedLocal = body.localPosition;
                CoopBehaviour coop = CoopBehaviour.Instance;
                bool typing = coop != null && coop.MenuTypingText;
                if (!Runtime.CoopKeybinds.SuppressGameplayInput && !GameState.inCursorMenu && !typing &&
                    Time.time - _downAt >= MinDownSeconds && Input.GetKeyDown(KeyCode.Space)) GetUp(place: true);
            }
            catch (Exception e)
            {
                Plugin.Logger.ReportError("[Knockdown] could not drive the fallen body", e.Message, ref _report);
                GetUp(place: false);
            }
        }

        private void GetUp(bool place)
        {
            try
            {
                Transform ctrl = Refs.charController != null ? Refs.charController.transform : null;
                CharacterController cc = Refs.charController;
                if (place && ctrl != null && cc != null && _body != null && ctrl.parent == _body.transform.parent)
                {
                    // The middle of the lying body, raised so the standing capsule clears the deck.
                    Transform body = _body.transform;
                    Vector3 centre = body.localPosition + body.localRotation * Vector3.Scale(body.localScale, cc.center);
                    float lift = Mathf.Max(0f, cc.height * .5f - cc.radius) * body.localScale.y + .05f;
                    ctrl.localPosition = centre - ctrl.localRotation * Vector3.Scale(ctrl.localScale, cc.center) + Vector3.up * lift;
                }
            }
            catch (Exception e) { Plugin.Logger.ReportError("[Knockdown] could not stand the player up", e.Message, ref _report); }
            if (_body != null) UnityEngine.Object.Destroy(_body);
            _body = null;
            ReleaseBodyMaterial();
            _immuneUntil = Time.time + ImmuneSeconds;
            _releasedPointers.Clear();
            _releaseAfterConsume.Clear();
            try
            {
                var coop = CoopBehaviour.Instance;
                if (coop?.HostPause is HostPauseSync pause && (pause.Frozen || coop.Pause?.Active == true))
                    pause.RestoreControlWhenReady();
                else if (!Held()) Refs.SetPlayerControl(true);
            }
            catch (Exception e) { Plugin.Logger.ReportError("[Knockdown] could not give control back", e.Message, ref _report); }
            Plugin.Logger.LogInfo("[Knockdown] up");
        }

        private void ReleaseBodyMaterial()
        {
            if (_bodyMaterial != null) UnityEngine.Object.Destroy(_bodyMaterial);
            _bodyMaterial = null;
        }

        /// <summary>Something of the game or the session holds the player's control: a bed, a sleep, a
        /// recovery (passing out), the host's pause. The player then does not lie there, and gets no
        /// control back from here.</summary>
        private static bool Held()
        {
            var coop = CoopBehaviour.Instance;
            return GameState.inBed != null || GameState.sleeping || GameState.recovering ||
                   (SleepSync.Instance != null && SleepSync.Instance.ClientAsleep) ||
                   (coop?.HostPause != null && coop.HostPause.Frozen);
        }

        /// <summary>Called from the prefix of <c>GoPointer.LateUpdate</c>, inside the local input scope
        /// that forwards interactions. A fallen player lets go of the held item and the held control
        /// once, and then points at nothing: true skips the game's pointer.</summary>
        internal bool HandlePointer(GoPointer pointer)
        {
            if (_body == null) return false;
            if (RetryReleaseAfterConsume(pointer)) return true;
            ReleasePointerOnce(pointer);
            if (HelmVRCompat.TryGetHands(out var left, out var right))
            { ReleasePointerOnce(left); ReleasePointerOnce(right); }
            return true;
        }

        private void ReleasePointerOnce(GoPointer pointer)
        {
            if (pointer == null || RetryReleaseAfterConsume(pointer) || !_releasedPointers.Add(pointer)) return;
            if (pointer.GetHeldItem() is ShipItem held && NativeConsumptionPatches.BlocksPendingItem(held))
            {
                _releaseAfterConsume[pointer] = held;
                InputScopePatches.ReleaseClick(pointer);
                return;
            }
            ReleasePointer(pointer);
        }

        private bool RetryReleaseAfterConsume(GoPointer pointer)
        {
            if (pointer == null || !_releaseAfterConsume.TryGetValue(pointer, out var held)) return false;
            // The server might have retired the consumed item, or the pointer
            // might already hold something else. Never drop a replacement.
            if (held == null || pointer.GetHeldItem() != held)
            { _releaseAfterConsume.Remove(pointer); return false; }
            if (NativeConsumptionPatches.BlocksPendingItem(held)) return false;
            _releaseAfterConsume.Remove(pointer);
            ReleasePointer(pointer);
            return true;
        }

        private void ReleasePointer(GoPointer pointer)
        {
            if (pointer == null) return;
            try
            {
                PickupableItem held = pointer.GetHeldItem();
                if (held != null)
                {
                    _released = held as ShipItem;
                    _releasedUntil = Time.time + OwnReleaseSeconds;
                    ThrowPower?.SetValue(pointer, 0f);   // a throw being wound up is not thrown
                    held.OnDrop();
                    pointer.DropItem();
                }
                InputScopePatches.ReleaseClick(pointer);
            }
            catch (Exception e) { Plugin.Logger.ReportError("[Knockdown] could not let go", e.Message, ref _report); }
        }

        /// <summary>How far the body has turned from standing, in the axes of the render frame.</summary>
        private Quaternion Tilt(Transform player)
        {
            Quaternion frame = Rot(player.parent);
            Quaternion local = _body.transform.localRotation * Quaternion.Inverse(_bodyRot0);
            return frame * local * Quaternion.Inverse(frame);
        }

        private void Show(Camera camera)
        {
            try
            {
                if (_moved || _body == null || camera != Camera.main ||
                    Plugin.Cfg?.ReduceKnockdownCameraMotion?.Value == true) return;
                Transform player = CoopBehaviour.Instance?.Players?.LocalPlayer;
                if (player == null) return;
                var eye = camera.transform;
                _savedPosition = eye.localPosition; _savedRotation = eye.localRotation; _movedCamera = camera; _moved = true;
                Quaternion tilt = Tilt(player);
                eye.SetPositionAndRotation(player.position + tilt * (eye.position - player.position), tilt * eye.rotation);
            }
            catch (Exception e) { Plugin.Logger.ReportError("[Knockdown] camera", e.Message, ref _report); }
        }

        private void PutBack(Camera camera)
        {
            if (!_moved || camera != _movedCamera) return;
            _moved = false;
            if (_movedCamera != null) { _movedCamera.transform.localPosition = _savedPosition; _movedCamera.transform.localRotation = _savedRotation; }
            _movedCamera = null;
        }

        private static Transform FrameOf(Transform parent)
        {
            if (parent == null) return null;
            Transform world = Refs.shiftingWorld != null
                ? Refs.shiftingWorld
                : (FloatingOriginManager.instance != null ? FloatingOriginManager.instance.transform : null);
            return ReferenceEquals(parent, world) ? null : parent;
        }

        private static Quaternion Rot(Transform t) => t != null ? t.rotation : Quaternion.identity;

        /// <summary>The shortest distance between segments ab and cd; <paramref name="onCd"/> is the
        /// closest point of cd.</summary>
        internal static float SegmentDistance(Vector3 a, Vector3 b, Vector3 c, Vector3 d, out Vector3 onCd)
        {
            Vector3 u = b - a, v = d - c, w = a - c;
            float uu = Vector3.Dot(u, u), uv = Vector3.Dot(u, v), vv = Vector3.Dot(v, v), uw = Vector3.Dot(u, w), vw = Vector3.Dot(v, w);
            float den = uu * vv - uv * uv;
            float s = den > 1e-6f ? Mathf.Clamp01((uv * vw - vv * uw) / den) : 0f;
            float t = vv > 1e-6f ? Mathf.Clamp01((uv * s + vw) / vv) : 0f;
            // t was clamped: s for that t.
            s = uu > 1e-6f ? Mathf.Clamp01((uv * t - uw) / uu) : 0f;
            onCd = c + v * t;
            return Vector3.Distance(a + u * s, onCd);
        }
    }
}
