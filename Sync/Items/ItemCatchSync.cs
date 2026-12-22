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
    /// Lets the local player catch ANY thrown <see cref="ShipItem"/> (both small and <c>big</c>)
    /// out of mid-air by pressing PickUp with an empty hand. Evaluates trajectories in each item's
    /// local frame (deck or real-space), cancels <see cref="PlayerKnockdown"/>, clamps <c>big</c>
    /// catch offsets, and broadcasts a 3D catch sound.
    /// </summary>
    public sealed class ItemCatchSync
    {
        private const float WatchMetres = 5.5f;
        private const int LineOfSightMask = -67713029 & ~(1 << 4);

        private sealed class Track
        {
            public Transform Parent;
            public Vector3 Pos;
            public Vector3 PrevPos;
            public float Time;
            public float StepDt;
            public int Seen;
            public float Speed;
            public float VelTime;
        }

        private static readonly AccessTools.FieldRef<GoPointer, GoPointerButton> RefPointed =
            InitPointerFieldRef("pointedAtButton");
        private static readonly AccessTools.FieldRef<GoPointer, GoPointerButton> RefSticky =
            InitPointerFieldRef("stickyClickedButton");
        private static readonly AccessTools.FieldRef<GoPointer, GoPointerButton> RefClicked =
            InitPointerFieldRef("clickedButton");
        private static readonly FieldInfo FieldPointed =
            AccessTools.Field(typeof(GoPointer), "pointedAtButton");
        private static readonly FieldInfo FieldSticky =
            AccessTools.Field(typeof(GoPointer), "stickyClickedButton");
        private static readonly FieldInfo FieldClicked =
            AccessTools.Field(typeof(GoPointer), "clickedButton");

        private static AccessTools.FieldRef<GoPointer, GoPointerButton> InitPointerFieldRef(string name)
        {
            try { return AccessTools.FieldRefAccess<GoPointer, GoPointerButton>(name); }
            catch { return null; }
        }

        private readonly List<ShipItem> _loose = new List<ShipItem>();
        private readonly Dictionary<ShipItem, Track> _tracks = new Dictionary<ShipItem, Track>();
        private readonly List<ShipItem> _stale = new List<ShipItem>();

        private GoPointer _gp;
        private float _gpRetryAt;
        private ShipItem _held, _released;
        private float _releasedAt;
        private GoPointer _windowPointer;
        private float _windowUntil;
        private ShipItem _pendingCatch;
        private int _pendingCatchFrame;
        private int _lastTrackFrame = -1;
        private int _lastEvalFrame = -1;
        private float _lastReachAt;
        private bool _hasOriginOffset;
        private Vector3 _lastOriginOffset;

        public void Tick()
        {
            var coop = CoopBehaviour.Instance;
            if (coop == null) return;

            if (!CanCatchNow(coop))
            {
                _tracks.Clear();
                _held = null;
                _pendingCatch = null;
                _windowUntil = 0f;
                _windowPointer = null;
                return;
            }

            Camera cam = coop.Players?.PickRenderCamera();
            if (cam == null)
            {
                _tracks.Clear();
                _held = null;
                _pendingCatch = null;
                _windowUntil = 0f;
                _windowPointer = null;
                return;
            }

            WatchOwnRelease(coop.Items);

            if (_pendingCatch != null && Time.frameCount - _pendingCatchFrame > 1)
                _pendingCatch = null;

            float dt = Time.deltaTime;
            if (dt <= 0f) return;

            UpdateTracks(coop.Items, cam.transform.position);

            if (coop.Items.HasLocalHeldPickupable)
            {
                ClearCatchWindow();
                return;
            }

            // VR hands arm from each trigger; HandlePointer skips the off-hand cleanly when busy.
            if (HelmVRCompat.TryGetHands(out var left, out var right))
            {
                if (IsPointerFree(right) && right.MainButtonDown())
                {
                    if (IsPointerAvailableForCatch(right))
                    {
                        _windowUntil = Time.unscaledTime + ItemCatchGeometry.CatchWindowSeconds;
                        _windowPointer = right;
                    }
                    else ClearCatchWindow();
                }
                else if (IsPointerFree(left) && left.MainButtonDown())
                {
                    if (IsPointerAvailableForCatch(left))
                    {
                        _windowUntil = Time.unscaledTime + ItemCatchGeometry.CatchWindowSeconds;
                        _windowPointer = left;
                    }
                    else ClearCatchWindow();
                }

                if (_windowPointer != null && !IsPointerFree(_windowPointer))
                    ClearCatchWindow();
            }
            else
            {
                GoPointer ptr = DesktopPointer();
                if (!IsPointerFree(ptr))
                    ClearCatchWindow();
                else if (!GameState.inCursorMenu && GameInput.GetKeyDown(InputName.PickUp))
                {
                    if (IsPointerAvailableForCatch(ptr))
                    {
                        _windowUntil = Time.unscaledTime + ItemCatchGeometry.CatchWindowSeconds;
                        _windowPointer = ptr;
                    }
                    else ClearCatchWindow();
                }
            }

            if (_pendingCatch == null && _windowPointer != null && Time.unscaledTime <= _windowUntil &&
                _lastEvalFrame != Time.frameCount)
                EvaluateCatchWindow(coop, cam.transform, Time.time);
        }

        /// <summary>
        /// Called inside <c>GoPointer.LateUpdate</c> prefix (within <c>InteractionSource.LocalInput</c> scope).
        /// Returns <c>true</c> if a mid-air catch was executed this frame so vanilla pointer handling skips.
        /// </summary>
        internal bool HandlePointer(GoPointer pointer)
        {
            var coop = CoopBehaviour.Instance;
            if (coop == null || pointer == null) return false;

            bool isVr = HelmVRCompat.TryGetHands(out _, out _);
            if (!isVr && _gp == null) _gp = pointer;

            if (!CanCatchNow(coop) || coop.Items?.HasLocalHeldPickupable != false)
            {
                ClearCatchWindow();
                return false;
            }

            if (!IsPointerFree(pointer))
            {
                if (!isVr || ReferenceEquals(_windowPointer, pointer))
                    ClearCatchWindow();
                return false;
            }

            Camera cam = coop.Players?.PickRenderCamera();
            if (cam != null && Time.deltaTime > 0f)
                UpdateTracks(coop.Items, cam.transform.position);

            if (pointer.MainButtonDown())
            {
                if (IsPointerAvailableForCatch(pointer))
                {
                    _windowUntil = Time.unscaledTime + ItemCatchGeometry.CatchWindowSeconds;
                    _windowPointer = pointer;
                }
                else
                {
                    ClearCatchWindow();
                    return false;
                }
            }

            if (_windowPointer != null && !ReferenceEquals(_windowPointer, pointer))
                return false;

            if (_pendingCatch == null && ReferenceEquals(_windowPointer, pointer) &&
                Time.unscaledTime <= _windowUntil && _lastEvalFrame != Time.frameCount && cam != null)
            {
                EvaluateCatchWindow(coop, cam.transform, Time.time);
            }

            if (_pendingCatch == null || Time.frameCount - _pendingCatchFrame > 1)
            {
                _pendingCatch = null;
                return false;
            }

            if (PointedButton(pointer) != null && !IsPointerAvailableForCatch(pointer))
            {
                ClearCatchWindow();
                return false;
            }

            ShipItem item = _pendingCatch;
            ClearCatchWindow();

            if (!IsCatchableItem(coop.Items, item))
                return false;

            return ExecuteCatch(coop, pointer, item);
        }

        private void ClearCatchWindow()
        {
            _windowUntil = 0f;
            _windowPointer = null;
            _pendingCatch = null;
        }

        public void Clear()
        {
            _tracks.Clear();
            _loose.Clear();
            _stale.Clear();
            _gp = null;
            _gpRetryAt = 0f;
            _held = null;
            _released = null;
            _releasedAt = 0f;
            _windowUntil = 0f;
            _windowPointer = null;
            _pendingCatch = null;
            _pendingCatchFrame = 0;
            _lastTrackFrame = -1;
            _lastEvalFrame = -1;
            _lastReachAt = 0f;
            _hasOriginOffset = false;
        }

        private void WatchOwnRelease(ItemSync items)
        {
            ShipItem held = items?.LocalHeldItem;
            if (_held != null && !ReferenceEquals(held, _held))
            {
                _released = _held;
                _releasedAt = Time.time;
            }
            _held = held;
        }

        private void UpdateTracks(ItemSync items, Vector3 eyePos)
        {
            int frame = Time.frameCount;
            if (_lastTrackFrame == frame) return;
            _lastTrackFrame = frame;

            items.CollectLoose(_loose);
            if (_loose.Count == 0)
            {
                if (_tracks.Count > 0) _tracks.Clear();
                return;
            }

            float time = Time.time;
            Vector3 originOffset = CoordSpace.RealToLocal(Vector3.zero);
            bool shifting = CoordSpace.ShiftingThisFrame ||
                (_hasOriginOffset && (originOffset - _lastOriginOffset).sqrMagnitude > 1e-10f);
            _lastOriginOffset = originOffset;
            _hasOriginOffset = true;
            const float watchSqr = WatchMetres * WatchMetres;

            for (int i = 0; i < _loose.Count; i++)
            {
                ShipItem item = _loose[i];
                if (!ItemSync.IsLooseProjectileItem(item)) continue;
                Transform t = item.transform;
                Vector3 now = t.position;
                if ((now - eyePos).sqrMagnitude > watchSqr) continue;

                Transform parent = FrameOf(t.parent);
                Vector3 framed = parent != null ? t.localPosition : CoordSpace.LocalToReal(now);
                if (!_tracks.TryGetValue(item, out Track last))
                {
                    _tracks[item] = new Track
                    {
                        Parent = parent,
                        Pos = framed,
                        PrevPos = framed,
                        Time = time,
                        Seen = frame,
                    };
                    continue;
                }

                if (shifting || last.Parent != parent || last.Seen != frame - 1)
                {
                    last.Parent = parent;
                    last.Pos = framed;
                    last.PrevPos = framed;
                    last.Time = time;
                    last.StepDt = 0f;
                    last.Seen = frame;
                    last.Speed = 0f;
                    continue;
                }

                float elapsed = time - last.Time;
                if ((framed - last.Pos).sqrMagnitude < 1e-8f || elapsed <= 0f)
                {
                    last.Seen = frame;
                    if (time - last.VelTime > 0.1f)
                    {
                        last.Speed = 0f;
                        last.StepDt = 0f;
                        last.PrevPos = framed;
                    }
                    if (elapsed > 0.2f)
                        last.Time = time;
                    continue;
                }

                if (elapsed > 0.2f)
                {
                    last.Pos = framed;
                    last.PrevPos = framed;
                    last.Time = time;
                    last.StepDt = 0f;
                    last.Seen = frame;
                    last.Speed = 0f;
                    continue;
                }

                Vector3 before = parent != null ? parent.TransformPoint(last.Pos) : CoordSpace.RealToLocal(last.Pos);
                if ((now - before).sqrMagnitude < 1e-8f)
                {
                    last.Seen = frame;
                    continue;
                }

                Vector3 vel = (now - before) / elapsed;
                last.PrevPos = last.Pos;
                last.StepDt = elapsed;
                last.Speed = vel.magnitude;
                last.VelTime = time;
                last.Pos = framed;
                last.Time = time;
                last.Seen = frame;
            }

            if ((frame & 31) == 0) Forget(frame);
        }

        private static Transform FrameOf(Transform parent)
        {
            if (parent == null) return null;
            Transform world = Refs.shiftingWorld != null
                ? Refs.shiftingWorld
                : (FloatingOriginManager.instance != null ? FloatingOriginManager.instance.transform : null);
            return ReferenceEquals(parent, world) ? null : parent;
        }

        private void Forget(int frame)
        {
            if (_tracks.Count == 0) return;
            _stale.Clear();
            foreach (var kv in _tracks)
                if (kv.Key == null || kv.Value.Seen != frame) _stale.Add(kv.Key);
            for (int i = 0; i < _stale.Count; i++)
                _tracks.Remove(_stale[i]);
        }

        private void EvaluateCatchWindow(CoopBehaviour coop, Transform camTransform, float timeNow)
        {
            _lastEvalFrame = Time.frameCount;
            Vector3 eye = camTransform.position;
            Vector3 fwd = camTransform.forward;
            Vector3 up = camTransform.up;

            ShipItem bestItem = null;
            float bestScore = float.PositiveInfinity;
            ShipItem approachingItem = null;
            float approachingDist = float.PositiveInfinity;

            for (int i = 0; i < _loose.Count; i++)
            {
                ShipItem item = _loose[i];
                if (!IsCatchableItem(coop.Items, item)) continue;
                if (!_tracks.TryGetValue(item, out Track track) || track.Seen != Time.frameCount) continue;
                if (track.Speed < ItemCatchGeometry.MinSpeedMps || track.Speed > ItemCatchGeometry.MaxSpeedMps ||
                    track.StepDt <= 0f || FrameOf(item.transform.parent) != track.Parent) continue;

                Vector3 cur = item.transform.position;
                Vector3 before = track.Parent != null ? track.Parent.TransformPoint(track.PrevPos) : CoordSpace.RealToLocal(track.PrevPos);
                Vector3 vel = (cur - before) / track.StepDt;
                bool selfRelease = ReferenceEquals(item, _released);
                float sinceRelease = selfRelease ? timeNow - _releasedAt : 99f;

                if (ItemCatchGeometry.EvaluateCandidate(
                    eye.x, eye.y, eye.z,
                    fwd.x, fwd.y, fwd.z,
                    up.x, up.y, up.z,
                    before.x, before.y, before.z,
                    cur.x, cur.y, cur.z,
                    vel.x, vel.y, vel.z,
                    item.big,
                    selfRelease,
                    sinceRelease,
                    out float score))
                {
                    if (score < bestScore && HasLineOfSight(eye, item))
                    {
                        bestScore = score;
                        bestItem = item;
                    }
                }
                else if ((!selfRelease || sinceRelease >= ItemCatchGeometry.OwnReleaseGraceSeconds) &&
                         ItemCatchGeometry.IsApproachingReach(
                    eye.x, eye.y, eye.z,
                    fwd.x, fwd.y, fwd.z,
                    cur.x, cur.y, cur.z,
                    vel.x, vel.y, vel.z,
                    out float dist))
                {
                    if (dist < approachingDist && HasLineOfSight(eye, item))
                    {
                        approachingDist = dist;
                        approachingItem = item;
                    }
                }
            }

            if (bestItem != null)
            {
                _pendingCatch = bestItem;
                _pendingCatchFrame = Time.frameCount;
                coop.Knockdown?.SuppressHitThisFrame(bestItem);
                coop.Players?.ReachFor(bestItem.transform, Vector3.zero, 0.25f);
                _lastReachAt = Time.unscaledTime;
            }
            else if (approachingItem != null && Time.unscaledTime - _lastReachAt > 0.2f)
            {
                coop.Players?.ReachFor(approachingItem.transform, Vector3.zero, 0.22f);
                _lastReachAt = Time.unscaledTime;
            }
        }

        private bool ExecuteCatch(CoopBehaviour coop, GoPointer pointer, ShipItem item)
        {
            Vector3 savedPos = item.transform.position;
            if (item.big)
            {
                Transform pt = pointer.transform;
                Vector3 localPos = pt.InverseTransformPoint(savedPos);
                ItemCatchGeometry.ClampBigCatchLocalOffset(
                    localPos.x, localPos.y, localPos.z, item.holdDistance,
                    out float cx, out float cy, out float cz);
                item.transform.position = pt.TransformPoint(new Vector3(cx, cy, cz));
            }

            pointer.PickUpItem(item);
            if (!ReferenceEquals(pointer.GetHeldItem(), item))
            {
                if (item.big) item.transform.position = savedPos;
                return false;
            }

            if (SessionGateway.IsBubbleLeader())
            {
                try
                {
                    var irb = item.GetItemRigidbody();
                    var rb = irb != null ? irb.GetBody() : null;
                    if (rb != null && !rb.isKinematic)
                    {
                        rb.velocity = Vector3.zero;
                        rb.angularVelocity = Vector3.zero;
                    }
                }
                catch { }
            }

            GoPointerButton pointed = PointedButton(pointer);
            if (ReferenceEquals(pointed, item) ||
                (pointed != null && ReferenceEquals(pointed.GetComponent<ShipItem>(), item)))
            {
                if (RefPointed != null) RefPointed(pointer) = null;
                else FieldPointed?.SetValue(pointer, null);
            }

            coop.Knockdown?.NotifyCaught(item);
            _tracks.Remove(item);
            _held = item;
            if (ReferenceEquals(_released, item)) _released = null;

            PlayerActionAudioCatalog.PlayLocalCatch(item.big);
            coop.PlayerSounds?.NotifyLocal(PlayerSoundKind.ItemCatch, 0, item.big ? (byte)1 : (byte)0);
            Plugin.Logger.LogInfo("[ItemCatch] caught '" + item.name + "' big=" + item.big);
            return true;
        }

        private bool CanCatchNow(CoopBehaviour coop)
        {
            if (coop == null || !SessionGateway.IsGameplayConnected() || !coop.PlayingCoop || !CoordSpace.Ready)
                return false;
            if (Refs.charController == null || GameState.inCursorMenu || GameState.inBed != null ||
                GameState.sleeping || GameState.recovering || GameState.currentShipyard != null || BoatCamera.on)
                return false;
            if (FreeCamCompat.IsFreeCameraOn || FreeCamCompat.IsPhotoModeOpen) return false;
            if (!Refs.charController.enabled && (Refs.ovrController == null || !Refs.ovrController.enabled) &&
                coop.Sit?.Sitting != true)
                return false;
            if (SleepSync.Instance != null && SleepSync.Instance.ClientAsleep) return false;
            if (coop.WorldGameplayPaused) return false;
            if (coop.Knockdown != null && coop.Knockdown.Down) return false;
            if (coop.CoopMenuOpen || coop.GameMenu?.WorldMenuOpen == true) return false;
            if (EconomyUI.instance != null && EconomyUI.instance.uiActive) return false;
            if (coop.Dice?.Input?.CloseUp != null && coop.Dice.Input.CloseUp.Active) return false;
            if (MapTableCamera.instance != null && MapTableCamera.instance.cam != null && MapTableCamera.instance.cam.enabled)
                return false;
            if (coop.Items == null) return false;
            return true;
        }

        private static bool IsCatchableItem(ItemSync items, ShipItem item)
        {
            if (items == null || item == null || !item.sold || item.nailed || item.unclickable) return false;
            if (!ReferenceEquals(item.held, null) || !item.gameObject.activeInHierarchy) return false;
            if (items.HeldByRemotePlayer(item)) return false;
            if (ItemComponents.InStove(item)) return false;
            if (items.IsPendingChopOutput(item) || items.IsPendingConversionTarget(item)) return false;
            var irb = item.GetItemRigidbody();
            if (irb != null && (irb.attached || irb.inStove || irb.GetCurrentBox() != null || irb.GetCurrentInventorySlot() != null))
                return false;
            return true;
        }

        private static bool IsPointerFree(GoPointer pointer)
            => pointer != null && pointer.GetHeldItem() == null && StickyButton(pointer) == null && ClickedButton(pointer) == null;

        private bool IsPointerAvailableForCatch(GoPointer pointer)
        {
            GoPointerButton pointed = PointedButton(pointer);
            if (pointed == null) return true;
            var shipItem = pointed as ShipItem ?? pointed.GetComponent<ShipItem>();
            return shipItem != null && _tracks.TryGetValue(shipItem, out Track t) &&
                   t.Seen == Time.frameCount &&
                   t.Speed >= ItemCatchGeometry.MinSpeedMps && t.Speed <= ItemCatchGeometry.MaxSpeedMps;
        }

        private static bool HasLineOfSight(Vector3 eye, ShipItem item)
        {
            if (item == null) return false;
            int mask = LineOfSightMask;
            if (Refs.charController != null)
                mask &= ~(1 << Refs.charController.gameObject.layer);

            var col = item.GetComponent<Collider>();
            Vector3 target = (col != null && col.enabled) ? col.bounds.center : item.transform.position;
            if (!Physics.Linecast(eye, target, out RaycastHit hit, mask, QueryTriggerInteraction.Ignore))
                return true;

            Transform ht = hit.transform;
            if (ht == null) return true;
            if (ht == item.transform || ht.IsChildOf(item.transform)) return true;
            var irb = item.GetItemRigidbody();
            if (irb != null && (ht == irb.transform || ht.IsChildOf(irb.transform))) return true;
            return false;
        }

        private GoPointer DesktopPointer()
        {
            if (_gp != null && _gp.gameObject.activeInHierarchy) return _gp;
            if (Time.unscaledTime < _gpRetryAt) return null;
            _gpRetryAt = Time.unscaledTime + 1f;
            _gp = UnityEngine.Object.FindObjectOfType<GoPointer>();
            return _gp;
        }

        private static GoPointerButton PointedButton(GoPointer pointer)
        {
            if (pointer == null) return null;
            if (RefPointed != null) return RefPointed(pointer);
            return FieldPointed?.GetValue(pointer) as GoPointerButton;
        }

        private static GoPointerButton StickyButton(GoPointer pointer)
        {
            if (pointer == null) return null;
            if (RefSticky != null) return RefSticky(pointer);
            return FieldSticky?.GetValue(pointer) as GoPointerButton;
        }

        private static GoPointerButton ClickedButton(GoPointer pointer)
        {
            if (pointer == null) return null;
            if (RefClicked != null) return RefClicked(pointer);
            return FieldClicked?.GetValue(pointer) as GoPointerButton;
        }
    }
}
