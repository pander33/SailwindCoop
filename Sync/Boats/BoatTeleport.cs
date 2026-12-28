using System;
using System.Reflection;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// The F8 "Teleport to boat" action: puts the local player back on a deck — after falling
    /// overboard, or when the boat sailed off without them. Purely local: the pose reaches the others
    /// through <see cref="PlayerSync"/> like any other step, so there is no message and nothing for
    /// the host to decide.
    ///
    /// <para>Boarding goes through the game's own <c>PlayerEmbarkerNew</c>, in the order it uses when
    /// the player jumps aboard: name the boat, move the embark capsule onto the boat's static walk
    /// copy, <c>PlayerEmbark</c>. The character controller is the master of the player's position
    /// (<c>PlayerControllerMirror</c> copies its local position to the observer every frame), and on
    /// board it lives under that walk copy, so a deck spot is the same local point in both.</para>
    /// </summary>
    public sealed partial class BoatTeleport
    {
        private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

        private readonly PlayerSync _players;

        private PlayerEmbarkerNew _emb;
        private float _nextEmbarkerScan;
        private bool _pending;

        // The last place the player stood on a deck, in the hull's own space.
        private Transform _deckBoat;
        private Vector3 _deckPos;

        private FieldInfo _fCurrentBoat;
        private MethodInfo _mToWalkCol, _mEmbark, _mDisembark;
        private bool _reflected;

        private bool _targetPending;
        private ushort _targetBoatIndex;
        private Vector3 _targetRealPos;
        private float _targetDeadline;
        private bool _targetDisembarked;
        private Guid _crewJoinVessel;
        internal bool Busy => _pending || _targetPending;
        internal bool JoiningCrewVessel => _targetPending && _crewJoinVessel != Guid.Empty;
        internal bool WakingForJoin(ushort index, Guid vessel) =>
            JoiningCrewVessel && index == _targetBoatIndex && vessel == _crewJoinVessel;

        /// <summary>Called once per request: success flag and a line for the menu.</summary>
        public Action<bool, string> Done;

        public BoatTeleport(PlayerSync players) => _players = players;

        public bool Available => GameState.playing && !GameState.currentlyLoading;

        /// <summary>Runs on the next <see cref="Tick"/>, not from OnGUI: the game recomputes its
        /// swimming flags in LateUpdate, and they must see the new position before the next physics
        /// step — a player still flagged as swimming is put off the boat again.</summary>
        public void Request() { _pending = true; }
        public void RequestTargetBoat(ushort boatIndex, Vector3 realPos, Guid crewJoinVessel = default)
        {
            if (_targetPending) Clear();
            _crewJoinVessel = crewJoinVessel;
            _targetBoatIndex = boatIndex;
            _targetRealPos = realPos;
            _targetDeadline = Time.unscaledTime + 15f;
            _targetDisembarked = false;
            _targetPending = boatIndex > 0 && boatIndex < BoatLocator.NoBoat;
        }

        internal void StopPendingCrewJoin()
        {
            if (!JoiningCrewVessel) return;
            _crewJoinVessel = Guid.Empty; // server already cancelled, do not echo it into a later join
            Clear();
        }

        public void Clear()
        {
            Guid cancelled = _crewJoinVessel;
            _crewJoinVessel = Guid.Empty;
            if (cancelled != Guid.Empty)
                CoopBehaviour.Instance?.Dedicated?.SendCrewAction(new CrewActionRequestMsg
                {
                    Action = CrewActionKind.CancelVesselTeleport, TargetVesselId = cancelled,
                });
            if (_targetDisembarked)
            {
                CharacterController cc = Refs.charController;
                if (cc != null && !cc.enabled)
                    cc.enabled = true;
            }
            _pending = false;
            _targetPending = false;
            _targetDisembarked = false;
        }

        public void Tick()
        {
            if (!Available)
            {
                Clear();
                return;
            }
            if (_targetPending)
            {
                TickTargetBoat();
                return;
            }
            RememberDeck();
            if (!_pending) return;
            _pending = false;

            bool ok = false;
            string text;
            try { ok = Run(out text); }
            catch (Exception e)
            {
                text = "Teleport failed: " + e.Message;
                Plugin.Logger.LogWarning("[BoatTeleport] " + e);
            }
            Plugin.Logger.LogInfo("[BoatTeleport] " + (ok ? "done: " : "refused: ") + text);
            Done?.Invoke(ok, text);
        }

        private PlayerEmbarkerNew Embarker()
        {
            if (_emb != null) return _emb;
            if (Time.unscaledTime < _nextEmbarkerScan) return null;
            _nextEmbarkerScan = Time.unscaledTime + 1f;
            _emb = UnityEngine.Object.FindObjectOfType<PlayerEmbarkerNew>();
            return _emb;
        }

        private void RememberDeck()
        {
            var emb = Embarker();
            CharacterController cc = Refs.charController;
            if (emb == null || cc == null) return;
            // Standing, and boarded as far as the game is concerned: a fall past the rail or a climb
            // up the rigging must not become the place to come back to. Not debugOutCurrentBoat: it
            // goes stale when another boat's embark trigger brushes past (LocalEmbark).
            Transform boat = LocalEmbark.Hull();
            if (boat == null || !cc.enabled || !cc.isGrounded) return;
            _deckBoat = boat;
            _deckPos = cc.transform.localPosition;
        }

        private bool Run(out string text)
        {
            var emb = Embarker();
            CharacterController cc = Refs.charController;
            if (emb == null || cc == null || emb.playerObserver == null) { text = "The player is not ready yet"; return false; }
            if (GameState.inBed || !cc.enabled) { text = "Not available while asleep or paused"; return false; }

            Transform hull = PickBoat(out bool tooFar);
            if (hull == null)
            {
                text = tooFar ? "The boat is too far away to board" : "No boat to teleport to";
                return false;
            }

            Transform walk = WalkCopy(hull);
            if (walk == null) { text = "This boat cannot be boarded"; return false; }
            if (!PickSpot(hull, walk, cc, out Vector3 pos, out string spot))
            {
                text = "No place to stand found on the boat";
                return false;
            }

            ReleaseHands();

            Transform ctrl = cc.transform;
            bool aboard = GameState.currentBoat == hull && ctrl.parent == walk;
            // A character controller that stays enabled can put itself back where it was.
            bool embarkedNow = false;
            cc.enabled = false;
            try
            {
                if (aboard)
                {
                    ctrl.localPosition = pos;
                    emb.playerObserver.localPosition = pos;
                    embarkedNow = true;
                }
                else if (Reflect())
                {
                    emb.playerObserver.position = hull.TransformPoint(pos);
                    _fCurrentBoat.SetValue(emb, new EmbarkBoat(hull, walk));
                    emb.debugOutCurrentBoat = hull;
                    _mToWalkCol.Invoke(emb, null);
                    _mEmbark.Invoke(emb, null);
                    embarkedNow = true;
                }
                else
                {
                    // The game's embark members are gone: stand the player on the deck and leave the
                    // boarding to the boat's own trigger.
                    ctrl.position = hull.TransformPoint(pos);
                    emb.playerObserver.position = ctrl.position;
                }
            }
            finally { cc.enabled = true; }
            Physics.SyncTransforms();
            if (embarkedNow) PlayerEmbarkGuard.SyncAfterScriptedEmbark(emb, hull, walk);

            text = "Teleported to the boat (" + spot + ")";
            return true;
        }

        private bool Reflect()
        {
            if (!_reflected)
            {
                _reflected = true;
                Type t = typeof(PlayerEmbarkerNew);
                _fCurrentBoat = t.GetField("currentBoat", Private);
                _mToWalkCol = t.GetMethod("TeleportToWalkCol", Private, null, Type.EmptyTypes, null);
                _mEmbark = t.GetMethod("PlayerEmbark", Private, null, Type.EmptyTypes, null);
                _mDisembark = t.GetMethod("PlayerDisembark", Private, null, Type.EmptyTypes, null);
                if (_fCurrentBoat == null || _mToWalkCol == null || _mEmbark == null)
                    Plugin.Logger.LogWarning("[BoatTeleport] PlayerEmbarkerNew members not found, boarding is left to the boat trigger");
            }
            return _fCurrentBoat != null && _mToWalkCol != null && _mEmbark != null;
        }

        private void TickTargetBoat()
        {
            if (GameState.inBed)
            {
                Clear();
                Done?.Invoke(false, "Cannot join vessel while asleep");
                return;
            }
            if (Time.unscaledTime >= _targetDeadline)
            {
                Clear();
                Done?.Invoke(false, "Target vessel did not wake up in time");
                return;
            }

            var emb = Embarker();
            CharacterController cc = Refs.charController;
            if (emb == null || cc == null || emb.playerObserver == null || !CoordSpace.Ready)
                return;

            // Unlike initial spawn, a mid-session join has a valid source. Wait there
            // until the destination deck is usable, without unparenting or freezing.
            if (JoiningCrewVessel && GameState.recovering)
            {
                Clear();
                Done?.Invoke(false, "Vessel join cancelled during recovery");
                return;
            }
            if (!JoiningCrewVessel && !_targetDisembarked)
            {
                ReleaseHands();
                Reflect();
                if (GameState.currentBoat != null && _mDisembark != null)
                {
                    try { _mDisembark.Invoke(emb, null); } catch { }
                }
                if (_fCurrentBoat != null)
                {
                    try { _fCurrentBoat.SetValue(emb, null); } catch { }
                }
                emb.debugOutCurrentBoat = null;
                PlayerEmbarkGuard.SyncAfterScriptedDisembark(emb, clearCurrentBoat: true);
                Vector3 localTarget = CoordSpace.RealToLocal(_targetRealPos);
                cc.enabled = false;
                cc.transform.position = localTarget;
                emb.playerObserver.position = localTarget;
                Physics.SyncTransforms();
                _targetDisembarked = true;
                return;
            }

            CoopBehaviour coop = CoopBehaviour.Instance;
            Transform hull = ResolveBoatTransform(coop, _targetBoatIndex);
            if (hull == null && _targetBoatIndex >= Net.BoatSlots.LegacyStart &&
                coop != null && coop.Dedicated != null && coop.Dedicated.Bubbles != null &&
                coop.Dedicated.Bubbles.TryGetKnownVesselState(_targetBoatIndex, out VesselManifestDto manifest) && manifest != null && manifest.IsDynamicClone)
            {
                DynamicBoatCloneManager.EnsureVesselFromManifest(manifest);
                hull = ResolveBoatTransform(coop, _targetBoatIndex);
            }

            Transform walk = hull != null ? WalkCopy(hull) : null;
            Vector3 localTargetHold = CoordSpace.RealToLocal(_targetRealPos);
            bool nearTargetPos = hull != null && (hull.position - localTargetHold).sqrMagnitude <= 350f * 350f;
            if (hull == null || !hull.gameObject.activeInHierarchy ||
                walk == null || !walk.gameObject.activeInHierarchy ||
                IsFarGhostProxy(coop, hull) ||
                !nearTargetPos)
            {
                if (JoiningCrewVessel) return;
                cc.enabled = false;
                cc.transform.position = localTargetHold;
                emb.playerObserver.position = localTargetHold;
                return;
            }

            if (JoiningCrewVessel)
            {
                if (!cc.enabled || !Reflect() || _mDisembark == null ||
                    !PickSpot(hull, walk, cc, out Vector3 deck, out string landing))
                    return;
                JoinReadyDeck(emb, cc, hull, walk, deck, landing);
                return;
            }

            string spot = "amidships";
            Vector3 pos;
            if (!PickSpot(hull, walk, cc, out pos, out spot))
                pos = new Vector3(0f, 1.8f, 0f);

            bool embarkedNow = false;
            cc.enabled = false;
            try
            {
                if (Reflect())
                {
                    emb.playerObserver.position = hull.TransformPoint(pos);
                    _fCurrentBoat.SetValue(emb, new EmbarkBoat(hull, walk));
                    emb.debugOutCurrentBoat = hull;
                    _mToWalkCol.Invoke(emb, null);
                    _mEmbark.Invoke(emb, null);
                    embarkedNow = true;
                }
                else
                {
                    cc.transform.position = hull.TransformPoint(pos);
                    emb.playerObserver.position = cc.transform.position;
                }
            }
            finally { cc.enabled = true; }
            Physics.SyncTransforms();
            if (embarkedNow) PlayerEmbarkGuard.SyncAfterScriptedEmbark(emb, hull, walk);

            _targetPending = false;
            _targetDisembarked = false;
            Done?.Invoke(true, "Joined vessel #" + _targetBoatIndex + " (" + spot + ")");
        }

        private void JoinReadyDeck(PlayerEmbarkerNew emb, CharacterController cc, Transform hull,
            Transform walk, Vector3 deck, string landing)
        {
            LocalEmbark.TryGetFrame(out Transform oldHull, out Transform oldWalk);
            Vector3 oldLocal = cc.transform.localPosition;
            Vector3 oldWorld = emb.playerObserver.position;
            ReleaseHands();
            cc.enabled = false;
            bool arrived = false;
            try
            {
                if (oldHull != null) _mDisembark.Invoke(emb, null);
                emb.playerObserver.position = hull.TransformPoint(deck);
                _fCurrentBoat.SetValue(emb, new EmbarkBoat(hull, walk));
                emb.debugOutCurrentBoat = hull;
                _mToWalkCol.Invoke(emb, null);
                _mEmbark.Invoke(emb, null);
                arrived = LocalEmbark.Hull() == hull;
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[BoatTeleport] boarding failed: " + e.Message); }
            finally
            {
                bool restoredOld = false;
                try
                {
                    if (!arrived)
                    {
                        if (GameState.currentBoat != null) _mDisembark.Invoke(emb, null);
                        emb.playerObserver.position = oldWorld;
                        cc.transform.position = oldWorld;
                        if (oldHull != null && oldWalk != null)
                        {
                            emb.playerObserver.position = oldHull.TransformPoint(oldLocal);
                            _fCurrentBoat.SetValue(emb, new EmbarkBoat(oldHull, oldWalk));
                            emb.debugOutCurrentBoat = oldHull;
                            _mToWalkCol.Invoke(emb, null);
                            _mEmbark.Invoke(emb, null);
                            restoredOld = true;
                        }
                    }
                }
                finally
                {
                    cc.enabled = true;
                    if (arrived) _crewJoinVessel = Guid.Empty;
                    Clear();
                    Physics.SyncTransforms();
                    if (arrived) PlayerEmbarkGuard.SyncAfterScriptedEmbark(emb, hull, walk);
                    else if (restoredOld) PlayerEmbarkGuard.SyncAfterScriptedEmbark(emb, oldHull, oldWalk);
                    else PlayerEmbarkGuard.SyncAfterScriptedDisembark(emb);
                }
            }
            Done?.Invoke(arrived, arrived ? "Joined vessel #" + _targetBoatIndex + " (" + landing + ")" : "Could not board the vessel");
        }

        /// <summary>Pick a live WorldServer deck in the assigned bubble, or the last deck or owned boat in Solo.
        /// A boat outside the active bubble, a far-ghost proxy, or one switched off for distance has no simulated deck to stand on.</summary>
        private Transform PickBoat(out bool tooFar)
        {
            tooFar = false;
            var coop = CoopBehaviour.Instance;
            var auth = coop != null ? coop.Authority : null;
            bool bubbleMode = auth != null && auth.HasBubbleAssignment;

            if (IsWorldServerDeckUnavailable(coop, bubbleMode))
                return null;

            if (bubbleMode)
                return PickBubbleBoat(coop, auth, ref tooFar);

            if (Usable(_deckBoat, ref tooFar)) return _deckBoat;

            Transform owned = GameState.lastOwnedBoat;
            if (owned != null)
                foreach (Transform boat in BoatLocator.FindBoats())
                    if (boat != null && boat.IsChildOf(owned) && Usable(boat, ref tooFar)) return boat;

            foreach (Transform boat in BoatLocator.FindBoats())
                if (Usable(boat, ref tooFar)) return boat;
            return null;
        }

        private static bool IsWorldServerDeckUnavailable(CoopBehaviour coop, bool bubbleMode) =>
            coop?.HasDedicatedSceneOrTransition == true && (!coop.IsDedicatedActive || !bubbleMode);

        private Transform PickBubbleBoat(CoopBehaviour coop, CoopSessionContext auth, ref bool tooFar)
        {
            if (IsEligibleBubbleBoat(coop, _deckBoat, isPersonalOrAssigned: true, ref tooFar))
                return _deckBoat;

            if (_players != null && IsEligibleBubbleBoat(coop, _players.LocalBoat, isPersonalOrAssigned: true, ref tooFar))
                return _players.LocalBoat;

            SpawnGrantMsg grant = coop.Dedicated != null ? coop.Dedicated.PendingSpawnGrant : null;
            if (grant != null && grant.SupportKind == 1 && grant.BoatIndex < BoatLocator.NoBoat)
            {
                Transform assigned = ResolveBoatTransform(coop, grant.BoatIndex);
                if (IsEligibleBubbleBoat(coop, assigned, isPersonalOrAssigned: true, ref tooFar))
                    return assigned;
            }

            var ownedBoats = BoatLocator.FindBoats();
            Transform owned = GameState.lastOwnedBoat;
            if (owned != null)
            {
                for (int i = 0; i < ownedBoats.Count; i++)
                {
                    Transform boat = ownedBoats[i];
                    if (boat != null && boat.IsChildOf(owned) &&
                        IsEligibleBubbleBoat(coop, boat, isPersonalOrAssigned: true, ref tooFar))
                        return boat;
                }
            }

            for (int i = 0; i < ownedBoats.Count; i++)
            {
                Transform boat = ownedBoats[i];
                ushort idx = BoatLocator.IndexOf(boat);
                if (idx != BoatLocator.NoBoat && SessionGateway.SimulatesBoat(idx) &&
                    IsEligibleBubbleBoat(coop, boat, isPersonalOrAssigned: true, ref tooFar))
                    return boat;
            }
            for (int i = 0; i < ownedBoats.Count; i++)
            {
                if (IsEligibleBubbleBoat(coop, ownedBoats[i], isPersonalOrAssigned: true, ref tooFar))
                    return ownedBoats[i];
            }

            if (!auth.IsBubbleLeader && auth.LeaderNetId != 0u && _players != null)
            {
                int leaderBoatIdx = _players.GetLastBoatIndex(auth.LeaderNetId);
                if (leaderBoatIdx >= 0 && leaderBoatIdx < BoatLocator.NoBoat)
                {
                    Transform leaderBoat = ResolveBoatTransform(coop, (ushort)leaderBoatIdx);
                    if (IsEligibleBubbleBoat(coop, leaderBoat, isPersonalOrAssigned: false, ref tooFar))
                        return leaderBoat;
                }
            }

            var allBoats = BoatLocator.FindAllBoats();
            for (int i = 0; i < allBoats.Count; i++)
            {
                Transform boat = allBoats[i];
                ushort idx = BoatLocator.IndexOf(boat);
                if (idx != BoatLocator.NoBoat && SessionGateway.SimulatesBoat(idx) &&
                    IsEligibleBubbleBoat(coop, boat, isPersonalOrAssigned: false, ref tooFar))
                    return boat;
            }
            for (int i = 0; i < allBoats.Count; i++)
            {
                if (IsEligibleBubbleBoat(coop, allBoats[i], isPersonalOrAssigned: false, ref tooFar))
                    return allBoats[i];
            }
            return null;
        }

        private static Transform ResolveBoatTransform(CoopBehaviour coop, ushort boatIndex)
        {
            if (boatIndex == BoatLocator.NoBoat) return null;
            if (coop != null && coop.Boats != null)
            {
                Transform tracked = coop.Boats.GetBoatByIndex(boatIndex);
                if (tracked != null) return tracked;
            }
            return BoatLocator.FindByIndex(boatIndex);
        }

        private bool IsEligibleBubbleBoat(CoopBehaviour coop, Transform boat, bool isPersonalOrAssigned, ref bool tooFar)
        {
            if (boat == null) return false;
            if (IsFarGhostProxy(coop, boat))
            {
                tooFar = true;
                return false;
            }

            ushort idx = BoatLocator.IndexOf(boat);
            if (idx == BoatLocator.NoBoat) return false;

            bool inBubble = SessionGateway.SimulatesBoat(idx) || SessionGateway.DrivesRemoteBoat(idx);
            if (!inBubble)
            {
                if (isPersonalOrAssigned) tooFar = true;
                return false;
            }

            if (!boat.gameObject.activeInHierarchy)
            {
                tooFar = true;
                return false;
            }

            Transform walk = WalkCopy(boat);
            if (walk == null || !walk.gameObject.activeInHierarchy)
            {
                tooFar = true;
                return false;
            }
            return true;
        }

        private static bool IsFarGhostProxy(CoopBehaviour coop, Transform boat)
        {
            FarBoatRenderer farBoats = coop != null && coop.Dedicated != null ? coop.Dedicated.FarBoats : null;
            if (farBoats == null || boat == null) return false;
            for (Transform t = boat; t != null; t = t.parent)
            {
                if (farBoats.DrivesBody(t)) return true;
            }
            return false;
        }

        private static bool Usable(Transform boat, ref bool tooFar)
        {
            if (boat == null) return false;
            if (boat.gameObject.activeInHierarchy) return true;
            tooFar = true;
            return false;
        }

        private static Transform WalkCopy(Transform hull)
        {
            foreach (var col in hull.GetComponentsInChildren<BoatEmbarkCollider>(true))
                if (col != null && col.transform.parent == hull && col.walkCollider != null) return col.walkCollider;
            return null;
        }

        // isGrounded describes the last controller move. It may still be true on
        // the frame the observer crosses the rail. Recheck only when teleporting.
        private static bool HasDeckSupport(Transform walk, CharacterController cc, Vector3 local)
        {
            Vector3 up = walk.up;
            Vector3 feet = walk.TransformPoint(local + cc.center - Vector3.up * (cc.height * 0.5f));
            foreach (var hit in Physics.RaycastAll(feet + up * 0.5f, -up, 1f, ~0, QueryTriggerInteraction.Ignore))
                if (hit.collider != null && hit.collider.transform.IsChildOf(walk) &&
                    Vector3.Dot(hit.normal, up) >= 0.7f) return true;
            return false;
        }

        private bool PickSpot(Transform hull, Transform walk, CharacterController cc, out Vector3 pos, out string spot)
        {
            pos = Vector3.zero;
            if (_deckBoat == hull && HasDeckSupport(walk, cc, _deckPos))
            { pos = _deckPos; spot = "where you last stood"; return true; }
            if (_players != null && _players.TryGetCrewDeckPos(hull, out pos) && HasDeckSupport(walk, cc, pos))
            { spot = "next to the crew"; return true; }

            // Nobody has stood here in this session: drop a ray through the middle of the walk copy
            // and take the lowest floor, so a boom or a cabin roof above it is not chosen.
            spot = "amidships";
            Vector3 up = walk.up;
            bool found = false;
            float lowest = float.MaxValue;
            Vector3 floor = Vector3.zero;
            foreach (RaycastHit hit in Physics.RaycastAll(walk.position + up * 40f, -up, 80f, ~0, QueryTriggerInteraction.Ignore))
            {
                if (hit.collider == null || !hit.collider.transform.IsChildOf(walk)) continue;
                if (Vector3.Dot(hit.normal, up) < 0.7f) continue;
                float height = Vector3.Dot(hit.point - walk.position, up);
                if (height >= lowest) continue;
                lowest = height;
                floor = hit.point;
                found = true;
            }
            if (!found) return false;
            pos = walk.InverseTransformPoint(floor + up * (cc.height * 0.5f - cc.center.y + 0.3f));
            return true;
        }

        /// <summary>A rope end, an anchor or a winch in the hand is tied to where the player was.
        /// Ordinary items stay in the hand and come along.</summary>
        private static void ReleaseHands()
        {
            // The player asked for this, and it runs outside the game's input handlers: without the
            // input origin the release and the drop are not relayed, and the host keeps the winch held.
            using (InteractionContext.Begin(InteractionSource.LocalInput))
            foreach (var pointer in UnityEngine.Object.FindObjectsOfType<GoPointer>())
            {
                try
                {
                    PickupableItem held = pointer.GetHeldItem();
                    if (held != null && !(held is ShipItem)) pointer.DropItem();

                    foreach (string name in new[] { "clickedButton", "stickyClickedButton" })
                    {
                        var button = ItemComponents.Read<GoPointerButton>(pointer, name);
                        if (button == null) continue;
                        button.OnUnactivate(); button.OnUnactivate(pointer); button.Unclick(); button.UnStickyClick();
                        ItemComponents.Set(pointer, name, null);
                    }
                }
                catch (Exception e) { Plugin.Logger.LogWarning("[BoatTeleport] release hands: " + e.Message); }
            }
        }
    }
}
