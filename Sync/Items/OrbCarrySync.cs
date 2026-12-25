using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    public sealed partial class WindTotemSync
    {
        public static WindTotemSync Instance { get; private set; }
        private sealed class Carry
        {
            internal WindTotemOrb Orb;
            internal readonly ChangeStream Stream = new ChangeStream();
            internal OrbStateMsg SentState;
            internal readonly ChangeStream RequestStream = new ChangeStream();
            internal OrbBody SentRequest;
            internal OrbRequestMsg RemoteHeldPose;
            internal string Id, Parent;
            internal uint Holder, Revision, Request, AckActor, AckRequest;
            internal bool Slaved;
            // The remote copy's particles and sound are already off: OnDrop is not repeated every frame.
            internal bool Quiet;
            internal int OriginalLayer;
            internal readonly ItemStateGate Gate = new ItemStateGate();
            internal readonly ItemRequestOrder Order = new ItemRequestOrder();
            internal readonly NetTransform Pose = new NetTransform { SmoothUnderruns = true }, ParentPose = new NetTransform { SmoothUnderruns = true };
            internal long LastPushTick;
            internal Vector3 LastPushRealPos, LastPushParentReal;
            internal bool HasLastPush, NeedsScopedBaseline;
        }
        private readonly Dictionary<string, Carry> _orbs = new Dictionary<string, Carry>();
        private readonly Dictionary<string, OrbStateMsg> _waitingOrbs = new Dictionary<string, OrbStateMsg>();
        private readonly Dictionary<WindTotemOrb, Carry> _orbByInstance = new Dictionary<WindTotemOrb, Carry>();
        private uint _nextOrbRequest;
        private float _orbScan, _orbTimer;
        // The full search of all orbs (inactive ones too) costs ~1.5-2.0 ms. Active orbs bind themselves
        // through the WindTotemOrb.Update prefix (and PostPickup / on-demand FindOrb), so the full search
        // only runs on entering a world, on additive scene loads, or every 0.5 s while a host state waits
        // for its orb or the Update hook is missing — never on a steady-state timer.
        private const float OrbScanFast = 0.5f;
        private bool _orbScanDue = true;
        private readonly OrbStateMsg _orbProbe = new OrbStateMsg();
        internal void MarkOrbScanDue() => _orbScanDue = true;
        public string LastOrbAction { get; private set; } = "—";
        private static string Identity(Transform transform)
        {
            if (transform == null) return "";
            string path = "";
            for (var t = transform; t != null; t = t.parent)
            {
                int ordinal = 0;
                if (t.parent != null)
                { for (int i = 0; i < t.GetSiblingIndex(); i++) if (t.parent.GetChild(i).name == t.name) ordinal++; }
                else foreach (var root in t.gameObject.scene.GetRootGameObjects())
                { if (root.transform == t) break; if (root.name == t.name) ordinal++; }
                path = "/" + t.name + "[" + ordinal + "]" + path;
            }
            return transform.gameObject.scene.name + path;
        }
        private Carry BindOrb(WindTotemOrb orb)
        {
            if (orb == null || orb.totem == null || !orb.gameObject.scene.IsValid() || !orb.gameObject.scene.isLoaded) return null;
            if (_orbByInstance.TryGetValue(orb, out var bound) && bound.Orb == orb) return bound;
            string id = Identity(orb.transform), parent = Identity(orb.totem);
            if (_orbs.TryGetValue(id, out var carry)) { carry.Orb = orb; carry.Quiet = false; _orbByInstance[orb] = carry; return carry; }
            carry = new Carry { Orb = orb, Id = id, Parent = parent, OriginalLayer = orb.held != null ? 0 : orb.gameObject.layer };
            carry.Pose.InterpDelayMs = carry.ParentPose.InterpDelayMs = SessionGateway.IsBubbleLeader() ? 0 : 100;
            _orbs[id] = carry; _orbByInstance[orb] = carry;
            if (SessionGateway.IsBubbleLeader()) SendOrbState(carry, true);
            else if (SessionGateway.IsBubbleMember()) SessionGateway.Send(new OrbRequestMsg { OrbId = id, ParentId = parent, Action = OrbAction.Baseline }, DeliveryMethod.ReliableOrdered);
            return carry;
        }
        private Carry FindBound(string id, string parent)
            => _orbs.TryGetValue(id, out var carry) && carry.Orb != null && (parent == null || carry.Parent == parent) ? carry : null;
        private Carry FindOrb(string id, string parent = null)
        {
            var carry = FindBound(id, parent); if (carry != null) return carry;
            foreach (var orb in Resources.FindObjectsOfTypeAll<WindTotemOrb>())
                if (orb != null && orb.gameObject.scene.IsValid() && orb.gameObject.scene.isLoaded && Identity(orb.transform) == id &&
                    (parent == null || Identity(orb.totem) == parent)) return BindOrb(orb);
            return null;
        }
        private static bool Local(WindTotemOrb orb) => orb != null && orb.held != null && orb.held.GetHeldItem() == orb;
        internal void NotifyOrb(WindTotemOrb orb, bool held)
        {
            if (InteractionContext.Suppressed) return;
            NotifyOrbCore(orb, held);
        }

        internal static void ForceNotifyOrbDrop(WindTotemOrb orb)
        {
            if (orb == null || orb.held != null) return;
            Instance?.NotifyOrbCore(orb, held: false);
        }

        private void NotifyOrbCore(WindTotemOrb orb, bool held)
        {
            if (orb == null || !IsConnectedSession || !CoordSpace.Ready) return;
            var carry = BindOrb(orb); if (carry == null) return;
            if (!held && ReferenceEquals(_windOrb, orb)) ResetWindInputStream();
            RestoreOrb(carry); carry.Holder = held ? SessionGateway.LocalNetId() : 0; carry.Pose.Clear(); carry.ParentPose.Clear(); carry.HasLastPush = false; carry.Quiet = false;
            carry.RemoteHeldPose = null;
            orb.gameObject.layer = held ? 2 : carry.OriginalLayer;
            if (SessionGateway.IsBubbleMember()) SendOrbRequest(carry, held ? OrbAction.Pickup : OrbAction.Drop);
            else if (SessionGateway.IsBubbleLeader()) SendOrbState(carry, true);
            LastOrbAction = "out orb " + (held ? "pickup" : "drop") + " " + carry.Id;
        }
        private void CaptureOrb(Carry carry, OrbBody body)
        {
            body.OrbId = carry.Id; body.ParentId = carry.Parent; body.Tick = _clock.ServerTick;
            body.Held = Local(carry.Orb) || carry.Holder != 0;
            body.RealPos = CoordSpace.LocalToReal(carry.Orb.transform.position); body.Rot = carry.Orb.transform.rotation;
            body.ParentReal = CoordSpace.LocalToReal(carry.Orb.totem.position); body.ParentRot = carry.Orb.totem.rotation;
            if (!Local(carry.Orb) && carry.Holder != 0 && carry.RemoteHeldPose is OrbRequestMsg pose)
            {
                body.Tick = pose.Tick;
                body.RealPos = pose.RealPos; body.Rot = pose.Rot;
                body.ParentReal = pose.ParentReal; body.ParentRot = pose.ParentRot;
            }
        }
        private void SendOrbRequest(Carry carry, OrbAction action)
        {
            if (action != OrbAction.Pose) { if (++_nextOrbRequest == 0) ++_nextOrbRequest; carry.Request = _nextOrbRequest; carry.Gate.Begin(carry.Request); }
            var msg = new OrbRequestMsg { Action = action, RequestId = carry.Request }; CaptureOrb(carry, msg);
            bool reliable = action != OrbAction.Pose;
            if (action == OrbAction.Pose)
            {
                var mode = carry.RequestStream.Next(OrbPoseChanged(carry.SentRequest, msg));
                if (mode == StreamSend.None) return;
                reliable = mode == StreamSend.Reliable;
            }
            else carry.RequestStream.Sent(true);
            carry.SentRequest = msg;
            SessionGateway.Send(msg, reliable ? DeliveryMethod.ReliableOrdered : DeliveryMethod.Unreliable);
        }
        private void SendOrbState(Carry carry, bool reliable, bool periodic = false)
        {
            var msg = new OrbStateMsg { Revision = ++carry.Revision, Holder = Local(carry.Orb) ? SessionGateway.LocalNetId() : carry.Holder,
                Requester = carry.AckActor, RequestId = carry.AckRequest };
            CaptureOrb(carry, msg); SessionGateway.Send(msg, reliable ? DeliveryMethod.ReliableOrdered : DeliveryMethod.Unreliable);
            if (!periodic) carry.Stream.Sent(reliable);
            carry.SentState = msg;
        }
        private static bool OrbPoseChanged(OrbBody a, OrbBody b)
            => a == null || a.Held != b.Held || (a.RealPos - b.RealPos).sqrMagnitude > 1e-4f ||
               (a.ParentReal - b.ParentReal).sqrMagnitude > 1e-4f || Quaternion.Angle(a.Rot, b.Rot) > 0.1f || Quaternion.Angle(a.ParentRot, b.ParentRot) > 0.1f;
        private static bool OrbChanged(OrbStateMsg a, OrbBody b, uint holder)
            => a == null || a.Holder != holder || OrbPoseChanged(a, b);
        /// <summary>Host: an orb sends only while it or its totem moves or its holder changes.</summary>
        private void StreamOrb(Carry carry)
        {
            var probe = _orbProbe; CaptureOrb(carry, probe);
            var mode = carry.Stream.Next(OrbChanged(carry.SentState, probe, Local(carry.Orb) ? SessionGateway.LocalNetId() : carry.Holder));
            if (mode != StreamSend.None) SendOrbState(carry, mode == StreamSend.Reliable, periodic: true);
        }
        private void TickOrbs(float dt)
        {
            if (!IsConnectedSession || !GameState.playing || GameState.currentlyLoading || !CoordSpace.Ready) { _orbScanDue = true; return; }
            _orbTimer += dt;
            bool needPeriodic = _waitingOrbs.Count > 0 || !OrbCarryPatches.UpdateHooked;
            if (needPeriodic) _orbScan += dt;
            if (_orbScanDue || (needPeriodic && _orbScan >= OrbScanFast))
            {
                _orbScan = 0; _orbScanDue = false;
                foreach (var orb in Resources.FindObjectsOfTypeAll<WindTotemOrb>()) BindOrb(orb);
                // The search above bound every orb there is, so a waiting state looks only among the bound ones.
                if (_waitingOrbs.Count > 0)
                {
                    foreach (var pair in new List<KeyValuePair<string, OrbStateMsg>>(_waitingOrbs))
                    { var carry = FindBound(pair.Key, pair.Value.ParentId); if (carry != null) { ReceiveOrb(carry, pair.Value); _waitingOrbs.Remove(pair.Key); } }
                }
            }
            bool send = _orbTimer >= 1f / 15f; if (send) _orbTimer = 0;
            double localNow = _clock.LocalTimeMs;
            double serverNow = localNow + _clock.OffsetMs;
            bool isLeader = SessionGateway.IsBubbleLeader();
            bool isMember = SessionGateway.IsBubbleMember();
            foreach (var carry in _orbs.Values)
            {
                if (carry.Orb == null || carry.Orb.totem == null) continue;
                carry.Pose.InterpDelayMs = carry.ParentPose.InterpDelayMs = isLeader ? 0 : 100;
                if (Local(carry.Orb) || (isLeader && carry.Holder == 0)) RestoreOrb(carry);
                else if (!carry.Gate.Pending && carry.Pose.HasData && (isMember || carry.Holder != 0))
                {
                    SlaveOrb(carry);
                    PlayerSync.ApplyCarriedPose(carry.Pose, carry.Orb.transform, carry.Holder, localNow, serverNow);
                    PlayerSync.ApplyCarriedPose(carry.ParentPose, carry.Orb.totem, carry.Holder, localNow, serverNow,
                                                followCarrierPosition: false);
                    OrbVisual(carry);
                }
                if (!send) continue;
                if (isMember && carry.NeedsScopedBaseline)
                {
                    carry.NeedsScopedBaseline = false;
                    SessionGateway.Send(new OrbRequestMsg
                    {
                        OrbId = carry.Id, ParentId = carry.Parent, Action = OrbAction.Baseline,
                    }, DeliveryMethod.ReliableOrdered);
                }
                if (isLeader && (carry.RemoteHeldPose == null || Local(carry.Orb))) StreamOrb(carry);
                else if (isMember && Local(carry.Orb)) SendOrbRequest(carry, OrbAction.Pose);
            }
        }
        public void OnOrbRequest(OrbRequestMsg msg, NetPeer peer)
        {
            if (!SessionGateway.IsBubbleLeader()) return;
            uint actor = SessionGateway.SenderNetId(); if (actor == 0) return;
            var carry = FindOrb(msg.OrbId, msg.ParentId);
            if (carry == null)
            { SessionGateway.Send(new OrbStateMsg { OrbId = msg.OrbId, ParentId = msg.ParentId, Missing = true, Requester = actor, RequestId = msg.RequestId }, DeliveryMethod.ReliableOrdered); return; }
            if (msg.Action == OrbAction.Baseline) { SendOrbState(carry, true); return; }
            if (msg.Action == OrbAction.Pose ? !carry.Order.AcceptPose(actor, msg.RequestId, msg.Tick) :
                !carry.Order.Accept(actor, msg.RequestId, false)) return;
            uint previous = carry.Holder; carry.Holder = msg.Held ? actor : 0;
            carry.RemoteHeldPose = msg.Held ? msg : null;
            if (msg.Action != OrbAction.Pose) { carry.AckActor = actor; carry.AckRequest = msg.RequestId; carry.Pose.Clear(); carry.ParentPose.Clear(); carry.HasLastPush = false; }
            BufferOrb(carry, msg, msg.Tick);
            if (!Local(carry.Orb))
            {
                SlaveOrb(carry);
                if (msg.Action != OrbAction.Pose)
                {
                    carry.Pose.ApplyAt(carry.Orb.transform, msg.Tick);
                    carry.ParentPose.ApplyAt(carry.Orb.totem, msg.Tick);
                }
                OrbVisual(carry);
                if (!msg.Held) { RestoreOrb(carry); carry.Orb.OnDrop(); }
            }
            if (msg.Action != OrbAction.Pose)
            { SendOrbState(carry, true); if (previous != carry.Holder) LastOrbAction = "in orb " + msg.Action + " actor=" + actor + " " + carry.Id; }
            else if (carry.Holder != 0)
            {
                var probe = _orbProbe;
                CaptureOrb(carry, probe);
                var mode = carry.Stream.Next(OrbChanged(carry.SentState, probe, carry.Holder));
                if (mode != StreamSend.None)
                {
                    bool sendReliable = mode == StreamSend.Reliable || !SessionGateway.CanSendUnreliable();
                    SendOrbState(carry, sendReliable, periodic: true);
                    if (sendReliable && mode == StreamSend.Unreliable)
                        carry.Stream.Sent(true);
                }
            }
        }
        public void OnOrbState(OrbStateMsg msg, NetPeer peer)
        {
            if (!SessionGateway.IsBubbleMember() || !SessionGateway.IsFromServer(peer)) return;
            var carry = FindOrb(msg.OrbId, msg.ParentId);
            uint myNetId = SessionGateway.LocalNetId();
            if (msg.Missing)
            { carry?.Gate.Cancel(msg.Requester, msg.RequestId, myNetId); Plugin.Logger.LogWarning("[WindTotemSync] missing host orb=" + msg.OrbId + " parent=" + msg.ParentId + " request=" + msg.RequestId); return; }
            if (carry == null)
            {
                if (!_waitingOrbs.TryGetValue(msg.OrbId, out var previous) || unchecked((int)(msg.Revision - previous.Revision)) > 0) _waitingOrbs[msg.OrbId] = msg;
                return;
            }
            ReceiveOrb(carry, msg);
        }
        private void ReceiveOrb(Carry carry, OrbStateMsg msg)
        {
            if (!carry.Gate.Receive(msg.Revision, msg.Tick, msg.Requester, msg.RequestId, SessionGateway.LocalNetId(), out var semantic, out var pose) || Local(carry.Orb)) return;
            if (carry.Holder != msg.Holder) { carry.Pose.Clear(); carry.ParentPose.Clear(); carry.HasLastPush = false; }
            carry.Holder = msg.Holder; SlaveOrb(carry); BufferOrb(carry, msg, msg.Tick);
        }
        private static void BufferOrb(Carry carry, OrbBody msg, long tick)
        {
            Vector3 vel = Vector3.zero;
            Vector3 parentVel = Vector3.zero;
            if (carry.HasLastPush && tick > carry.LastPushTick)
            {
                float dt = (tick - carry.LastPushTick) / 1000f;
                if (dt > 0.001f && dt < 0.5f)
                {
                    vel = (msg.RealPos - carry.LastPushRealPos) / dt;
                    parentVel = (msg.ParentReal - carry.LastPushParentReal) / dt;
                }
            }
            carry.LastPushTick = tick;
            carry.LastPushRealPos = msg.RealPos;
            carry.LastPushParentReal = msg.ParentReal;
            carry.HasLastPush = true;
            carry.Pose.Push(tick, msg.RealPos, msg.Rot, vel);
            carry.ParentPose.Push(tick, msg.ParentReal, msg.ParentRot, parentVel);
        }
        private static void SlaveOrb(Carry carry)
        {
            if (!carry.Slaved) { carry.Slaved = true; carry.OriginalLayer = carry.Orb.gameObject.layer; }
            carry.Orb.gameObject.layer = carry.Holder != 0 ? 2 : carry.OriginalLayer;
        }
        private static void RestoreOrb(Carry carry)
        {
            if (!carry.Slaved || carry.Orb == null) return;
            carry.Orb.gameObject.layer = Local(carry.Orb) ? 2 : carry.OriginalLayer; carry.Slaved = false; carry.Pose.Clear(); carry.ParentPose.Clear(); carry.HasLastPush = false;
        }
        private static void OrbVisual(Carry carry)
        {
            var orb = carry.Orb;
            if (carry.Holder == 0) { if (!carry.Quiet) { orb.OnDrop(); carry.Quiet = true; } return; }
            carry.Quiet = false;
            float distance = Vector3.Distance(orb.transform.position, orb.totem.position), fraction = distance / orb.maxCarryDistance;
            if (orb.orbParticles != null)
            {
                var emission = orb.orbParticles.emission; emission.enabled = true; emission.rateOverTime = distance * 20;
                var main = orb.orbParticles.main; main.startSize = Mathf.Lerp(orb.particlesMinSize, orb.particlesMaxSize, fraction);
            }
            if (orb.audio != null)
            { orb.audio.volume = fraction; orb.audio.pitch = Mathf.Lerp(orb.minPitch, orb.maxPitch, fraction); if (!orb.audio.isPlaying) { orb.audio.enabled = true; orb.audio.Play(); } }
        }
        internal bool RemoteOrb(WindTotemOrb orb)
        {
            if (!IsConnectedSession || Local(orb)) return false;
            var carry = BindOrb(orb);
            return carry != null && (SessionGateway.IsBubbleMember() || carry.Holder != 0);
        }
        public void ClearRemoteActor(uint actor)
        {
            if (actor == 0) return;
            bool isLeader = SessionGateway.IsBubbleLeader();
            foreach (var carry in _orbs.Values)
            {
                carry.Order.RemoveActor(actor);
                if (!isLeader || carry.Holder != actor) continue;
                carry.RemoteHeldPose = null;
                if (carry.Orb == null || carry.Orb.totem == null)
                {
                    carry.Holder = 0;
                    carry.Slaved = false;
                    carry.Pose.Clear();
                    carry.ParentPose.Clear();
                    continue;
                }
                if (Local(carry.Orb))
                {
                    carry.Holder = SessionGateway.LocalNetId();
                    RestoreOrb(carry);
                    if (CoordSpace.Ready) SendOrbState(carry, true);
                    continue;
                }
                carry.Holder = 0;
                RestoreOrb(carry);
                carry.Orb.OnDrop();
                if (CoordSpace.Ready) SendOrbState(carry, true);
            }
        }
        public void OnBubbleAuthorityChanged(bool isLeader)
        {
            ResetWindInputStream();
            _waitingOrbs.Clear();
            _orbScanDue = true;
            _orbTimer = 0f;
            uint myNetId = SessionGateway.LocalNetId();
            foreach (var carry in _orbs.Values)
            {
                carry.RemoteHeldPose = null;
                carry.SentState = null;
                carry.SentRequest = null;
                carry.Stream.Reset();
                carry.RequestStream.Reset();
                carry.AckActor = 0u;
                carry.AckRequest = 0u;
                carry.HasLastPush = false;
                carry.Pose.Clear();
                carry.ParentPose.Clear();
                carry.Gate.Clear();
                if (Local(carry.Orb))
                {
                    carry.Holder = myNetId;
                    RestoreOrb(carry);
                }
                else
                {
                    if (isLeader && carry.Holder == myNetId)
                        carry.Holder = 0u;
                    RestoreOrb(carry);
                }
            }
        }

        internal void OnScopedOrbRouteChanged(bool producerChanged, bool isLeader)
        {
            if (producerChanged)
                OnBubbleAuthorityChanged(isLeader);
            else
            {
                ResetWindInputStream();
                _waitingOrbs.Clear();
            }
            foreach (var carry in _orbs.Values)
            {
                if (producerChanged) carry.Order.Clear();
                else
                {
                    // A pending action addressed to the old epoch is no
                    // longer correlated, but the same publisher still owns
                    // its revision/pose high-water marks.
                    var current = carry.Gate.CaptureSnapshot();
                    current.Pending = 0;
                    current.PendingSince = 0;
                    carry.Gate.Commit(current);
                    carry.Stream.Reset();
                    carry.RequestStream.Reset();
                }
                carry.NeedsScopedBaseline = !isLeader;
            }
        }

        private void ClearOrbs()
        {
            foreach (var carry in _orbs.Values) if (carry.Orb != null) { RestoreOrb(carry); if (!Local(carry.Orb)) carry.Orb.OnDrop(); }
            _orbs.Clear(); _orbByInstance.Clear(); _waitingOrbs.Clear(); _orbScan = _orbTimer = 0; _orbScanDue = true; _nextOrbRequest = 0; LastOrbAction = "—";
        }
    }
    internal static class OrbCarryPatches
    {
        internal static void Apply(Harmony harmony)
        {
            var hooks = new PatchHookCatalog();
            hooks.Install(typeof(GoPointer), "PickUpItem", new[] { typeof(PickupableItem) }, m => harmony.Patch(m, postfix: Callback(nameof(PostPickup))));
            hooks.Install(typeof(GoPointer), "DropItem", Type.EmptyTypes, m => harmony.Patch(m, prefix: Callback(nameof(PreDrop)), postfix: Callback(nameof(PostDrop))));
            hooks.Install(typeof(WindTotemOrb), "Update", Type.EmptyTypes, m => { harmony.Patch(m, prefix: Callback(nameof(PreUpdate))); UpdateHooked = true; });
            UnityEngine.SceneManagement.SceneManager.sceneLoaded -= OnSceneLoaded;
            UnityEngine.SceneManagement.SceneManager.sceneLoaded += OnSceneLoaded;
            PatchHealth.Report("Wind orb carry", hooks);
        }
        private static void OnSceneLoaded(UnityEngine.SceneManagement.Scene scene, UnityEngine.SceneManagement.LoadSceneMode mode)
            => WindTotemSync.Instance?.MarkOrbScanDue();
        /// <summary>The Update prefix binds every active orb, so the full orb search can be rare.</summary>
        internal static bool UpdateHooked { get; private set; }
        private static HarmonyMethod Callback(string name) => new HarmonyMethod(typeof(OrbCarryPatches).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic));
        private static void Report(Exception error) { try { Plugin.Logger?.LogWarning("[OrbCarryPatches] " + error); } catch { } }
        private static void PostPickup(PickupableItem item) => PatchGuard.Run(() => { if (item is WindTotemOrb orb && orb.held != null) WindTotemSync.Instance?.NotifyOrb(orb, true); }, Report);
        private static void PreDrop(GoPointer __instance, out WindTotemOrb __state)
        { WindTotemOrb state = null; PatchGuard.Run(() => state = __instance.GetHeldItem() as WindTotemOrb, Report); __state = state; }
        private static void PostDrop(WindTotemOrb __state) => PatchGuard.Run(() => { if (__state != null && __state.held == null) WindTotemSync.Instance?.NotifyOrb(__state, false); }, Report);
        // Every frame per orb: a plain try/catch, not PatchGuard (no closure per call).
        private static bool PreUpdate(WindTotemOrb __instance)
        {
            try { return !(WindTotemSync.Instance?.RemoteOrb(__instance) ?? false); }
            catch (Exception e) { Report(e); return true; }
        }
    }
}
