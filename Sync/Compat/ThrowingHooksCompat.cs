using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using BepInEx.Bootstrap;
using HarmonyLib;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    internal static class ThrowingHooksCompat
    {
        internal const string Guid = "vikingdmike.grapplinghook";
        internal static bool Ready { get => _adapterReady && ModApi.ModSyncOwnership.AdapterMayRun(Guid); private set => _adapterReady = value; }
        private static bool _adapterReady;

        private const float SendInterval = 0.1f;
        private const float LeaseSeconds = 1.5f;
        private static FieldInfo _instance;
        private static FieldInfo _phase;
        private static FieldInfo _target;
        private static FieldInfo _ropeLength;
        private static float _stiffness, _maxPull, _damping;
        private static MethodInfo _release;
        private static MethodInfo _handPoint;
        private static object _latchedPhase;
        private static bool _observedSession;
        private static int _sentTarget;
        private static int _sentPrefab;
        private static float _nextSend;
        private static CoopLog.Repeat _faults;

        private sealed class Tether
        {
            public NetPeer Peer;
            public ThrowingHookPullMsg State;
            public float ExpiresAt;
        }

        private static readonly Dictionary<uint, Tether> Tethers = new Dictionary<uint, Tether>();
        private static readonly List<uint> Expired = new List<uint>();

        internal static void ClearRemoteActor(uint netId)
        {
            if (netId != 0) Tethers.Remove(netId);
        }

        internal static void Init(Harmony harmony)
        {
            _adapterReady = false;
            if (!Chainloader.PluginInfos.TryGetValue(Guid, out var plugin) || plugin.Instance == null) return;
            try
            {
                var type = plugin.Instance.GetType().Assembly.GetType("GarfioMod.Plugin", throwOnError: true);
                _instance = AccessTools.DeclaredField(type, "Instancia");
                _phase = AccessTools.DeclaredField(type, "fase");
                _target = AccessTools.DeclaredField(type, "objetivo");
                _ropeLength = AccessTools.DeclaredField(type, "largo");
                _stiffness = ReadForceConstant(type, "Rigidez");
                _maxPull = ReadForceConstant(type, "TiroMax");
                _damping = ReadForceConstant(type, "Freno");
                _release = AccessTools.DeclaredMethod(type, "Soltar", new[] { typeof(string) });
                _handPoint = AccessTools.DeclaredMethod(type, "Mano", new[] { typeof(Transform) });
                var validate = AccessTools.DeclaredMethod(type, "Valido", new[] { typeof(ShipItem) });
                var physics = AccessTools.DeclaredMethod(type, "FixedUpdate", Type.EmptyTypes);
                var caughtFish = AccessTools.DeclaredMethod(type, "EngancharPez", new[] { typeof(ShipItem) });
                if (_instance?.IsStatic != true || _phase?.FieldType.IsEnum != true || _target?.FieldType != typeof(ShipItem) ||
                    _ropeLength?.FieldType != typeof(float) || _release == null || _handPoint?.ReturnType != typeof(Vector3) ||
                    validate?.ReturnType != typeof(string) || physics == null || caughtFish == null)
                    throw new MissingMemberException("Throwing Hooks tether or harpoon");
                _latchedPhase = Enum.Parse(_phase.FieldType, "Clavada");

                harmony.Patch(validate, postfix: Callback(nameof(PostValidateTarget)));
                harmony.Patch(physics, transpiler: Callback(nameof(GuardLocalForces)));
                harmony.Patch(caughtFish, prefix: Callback(nameof(PreHarpoonFish)));
                _adapterReady = true;
                Plugin.Logger.LogInfo("[ThrowingHooksCompat] Ready for Throwing Hooks " + plugin.Metadata.Version);
            }
            catch (Exception error) { PatchGuard.Fail(Report, error); }
        }

        private static HarmonyMethod Callback(string name) => new HarmonyMethod(typeof(ThrowingHooksCompat), name);
        private static float ReadForceConstant(Type type, string name)
        {
            var field = AccessTools.DeclaredField(type, name);
            if (field?.IsLiteral != true || field.FieldType != typeof(float))
                throw new MissingFieldException(type.FullName, name);
            return (float)field.GetRawConstantValue();
        }

        private static void PostValidateTarget(ShipItem __0, ref string __result)
        {
            var items = ItemSync.Instance;
            if (!Ready || items?.IsSessionActive != true || __0 == null) return;
            try
            {
                if (!items.TryFindThrowingHookTarget(__0, out int id, out _)) return;
                if (items.IsClientSession && __result == "esta fijo")
                    __result = null; // a loose puppet is kinematic here, but the host's body can move
                if (items.IsHostSession && __result == null && HasForeignTether(id, 0u))
                    __result = "ya tiene una cuerda";
            }
            catch (Exception error) { PatchGuard.Fail(Report, error); }
        }

        private static IEnumerable<CodeInstruction> GuardLocalForces(IEnumerable<CodeInstruction> instructions)
        {
            var call = AccessTools.Method(typeof(Rigidbody), nameof(Rigidbody.AddForce), new[] { typeof(Vector3), typeof(ForceMode) });
            var guardedCall = AccessTools.DeclaredMethod(typeof(ThrowingHooksCompat), nameof(ApplyLocalForce));
            var code = new List<CodeInstruction>(instructions);
            bool found = false;
            foreach (var instruction in code)
            {
                if (!instruction.Calls(call)) continue;
                instruction.opcode = OpCodes.Call;
                instruction.operand = guardedCall;
                found = true;
            }
            if (!found) throw new MissingMethodException("Throwing Hooks did not call Rigidbody.AddForce");
            return code;
        }

        private static void ApplyLocalForce(Rigidbody body, Vector3 force, ForceMode mode)
        {
            // Guests still run the mod's shortening, timeout, R/F input and local presentation.
            if (!Ready || ItemSync.Instance?.IsClientSession != true) body.AddForce(force, mode);
        }

        private static void PreHarpoonFish(ShipItem __0)
        {
            if (!Ready || ItemSync.Instance?.IsClientSession != true) return;
            PatchGuard.Run(() => ItemSync.Instance?.NotifyClientAuthored(__0), Report);
        }

        internal static void Tick()
        {
            var net = CoopBehaviour.Instance?.Net;
            if (!Ready || !SessionGateway.IsConnected() || !GameState.playing || GameState.currentlyLoading) return;
            _observedSession = true;
            if (!SessionGateway.IsBubbleMember() || !SessionGateway.HasRemoteModFeature(ModFeatures.ThrowingHooks)) return;
            float now = Time.unscaledTime;
            if (now < _nextSend) return;
            _nextSend = now + SendInterval;

            try
            {
                var instance = ReadInstance();
                var target = ReadLatchedTarget(instance);
                var camera = Camera.main;
                if (target == null || camera == null || !CoordSpace.Ready ||
                    !ItemSync.Instance.TryFindThrowingHookTarget(target, out int id, out int prefab, allowAboard: true))
                {
                    ReleaseSent(net);
                    return;
                }
                if (_sentTarget != id) ReleaseSent(net);
                var localHand = (Vector3)_handPoint.Invoke(null, new object[] { camera.transform });
                float ropeLength = Mathf.Max(0f, (float)_ropeLength.GetValue(instance));
                SessionGateway.Send(new ThrowingHookPullMsg
                {
                    Kind = ThrowingHookPullKind.Update, InstanceId = id, PrefabIndex = prefab,
                    HandReal = CoordSpace.LocalToReal(localHand), RopeLength = ropeLength,
                }, DeliveryMethod.ReliableOrdered);
                _sentTarget = id;
                _sentPrefab = prefab;
            }
            catch (Exception error) { Warn("tick tether", error); }
        }

        private static void ReleaseSent(CoopNet net)
        {
            if (_sentTarget == 0) return;
            SessionGateway.Send(ReleaseMessage(_sentTarget, _sentPrefab), DeliveryMethod.ReliableOrdered);
            _sentTarget = 0;
            _sentPrefab = 0;
        }

        internal static void OnPull(ThrowingHookPullMsg message, NetPeer peer)
        {
            var items = ItemSync.Instance;
            var net = CoopBehaviour.Instance?.Net;
            if (!Ready || !SessionGateway.IsConnected() || items == null || message == null) return;
            try
            {
                if (SessionGateway.IsBubbleMember())
                {
                    if (message.Kind != ThrowingHookPullKind.Release || message.InstanceId != _sentTarget ||
                        message.PrefabIndex != _sentPrefab) return;
                    var instance = ReadInstance();
                    if (ReadLatchedTarget(instance) != null)
                        _release.Invoke(instance, new object[] { "another crew member has the rope" });
                    _sentTarget = 0;
                    _sentPrefab = 0;
                    return;
                }
                uint actor = SessionGateway.SenderNetId();
                if (!SessionGateway.IsHostOrBubbleLeader() || actor == 0 ||
                    !SessionGateway.HasPeerModFeature(ModFeatures.ThrowingHooks)) return;
                Tethers.TryGetValue(actor, out var current);
                bool same = current?.State.InstanceId == message.InstanceId && current.State.PrefabIndex == message.PrefabIndex;
                if (message.Kind == ThrowingHookPullKind.Release)
                {
                    if (same) Tethers.Remove(actor);
                    return;
                }
                var target = items.FindByInstanceId(message.InstanceId);
                if (target == null) return; // the harpooned fish or a streamed object can still be registering
                if (!items.TryFindThrowingHookTarget(target, out _, out int prefab, allowAboard: same) || prefab != message.PrefabIndex)
                {
                    if (same) Tethers.Remove(actor);
                    SessionGateway.Send(ReleaseMessage(message.InstanceId, message.PrefabIndex), DeliveryMethod.ReliableOrdered);
                    return;
                }
                if (ReadLatchedTarget(ReadInstance()) == target || HasForeignTether(message.InstanceId, actor))
                {
                    SessionGateway.Send(ReleaseMessage(message.InstanceId, message.PrefabIndex), DeliveryMethod.ReliableOrdered);
                    return;
                }
                if (current == null) Tethers.Add(actor, current = new Tether());
                current.Peer = peer;
                current.State = message;
                current.ExpiresAt = Time.unscaledTime + LeaseSeconds;
            }
            catch (Exception error) { Warn("handle pull", error); }
        }

        internal static void HostFixedUpdate()
        {
            var net = CoopBehaviour.Instance?.Net;
            if (!Ready || Tethers.Count == 0 || !CoordSpace.Ready || ItemSync.Instance?.IsHostSession != true) return;
            try
            {
                Expired.Clear();
                float now = Time.unscaledTime;
                foreach (var entry in Tethers)
                {
                    var tether = entry.Value;
                    var state = tether.State;
                    var target = ItemSync.Instance.FindByInstanceId(state.InstanceId);
                    bool peerGone = !SessionGateway.IsDedicatedPlaying &&
                        (tether.Peer == null || tether.Peer.ConnectionState != ConnectionState.Connected);
                    if (now > tether.ExpiresAt || peerGone ||
                        !ItemSync.Instance.TryFindThrowingHookTarget(target, out _, out int prefab, allowAboard: true) ||
                        prefab != state.PrefabIndex)
                    {
                        Expired.Add(entry.Key);
                        if (!peerGone)
                            SessionGateway.Send(ReleaseMessage(state.InstanceId, state.PrefabIndex), DeliveryMethod.ReliableOrdered);
                        continue;
                    }
                    ApplyRope(target, CoordSpace.RealToLocal(state.HandReal), state.RopeLength);
                }
                foreach (var actor in Expired) Tethers.Remove(actor);
            }
            catch (Exception error) { Warn("apply host tether", error); }
            finally { Expired.Clear(); }
        }

        private static void ApplyRope(ShipItem target, Vector3 hand, float ropeLength)
        {
            var body = target.GetItemRigidbody()?.GetBody();
            if (body == null) return;
            var visualToProxy = body.transform.localToWorldMatrix * target.transform.worldToLocalMatrix;
            Vector3 offset = visualToProxy.MultiplyPoint3x4(hand) - body.position;
            float distance = offset.magnitude;
            float slack = distance - ropeLength;
            if (slack <= 0f || distance <= 0f) return;
            Vector3 direction = offset / distance;
            float acceleration = Mathf.Min(slack * _stiffness, _maxPull) - Vector3.Dot(body.velocity, direction) * _damping;
            if (acceleration > 0f) body.AddForce(direction * acceleration, ForceMode.Acceleration);
            if (slack > 0.8f)
                body.AddForce(visualToProxy.MultiplyVector(Vector3.up).normalized * Mathf.Min((slack - 0.8f) * 12f, 14f),
                    ForceMode.Acceleration);
            body.WakeUp();
            ItemSync.Instance?.MarkHostMoving(target);
        }

        internal static void OnAuthorityChanged()
        {
            Tethers.Clear();
            Expired.Clear();
            _sentTarget = 0;
            _sentPrefab = 0;
            _nextSend = 0f;
            if (!Ready) return;
            PatchGuard.Run(() =>
            {
                var instance = ReadInstance();
                if (instance != null && ReadLatchedTarget(instance) != null)
                    _release.Invoke(instance, new object[] { "authority changed" });
            }, Report);
        }

        internal static void Reset()
        {
            Tethers.Clear();
            Expired.Clear();
            _sentTarget = 0;
            _sentPrefab = 0;
            _nextSend = 0f;
            if (!Ready || !_observedSession) return;
            _observedSession = false;
            PatchGuard.Run(() =>
            {
                var instance = ReadInstance();
                if (instance != null) _release.Invoke(instance, new object[] { "co-op session ended" });
            }, Report);
        }

        private static object ReadInstance() => _instance.GetValue(null) is Component plugin && plugin != null ? plugin : null;

        private static ShipItem ReadLatchedTarget(object instance)
            => instance != null && _latchedPhase.Equals(_phase.GetValue(instance)) ? _target.GetValue(instance) as ShipItem : null;

        private static bool HasForeignTether(int id, uint exceptActor)
        {
            foreach (var entry in Tethers)
                if (entry.Key != exceptActor &&
                    (SessionGateway.IsDedicatedPlaying || (entry.Value.Peer != null && entry.Value.Peer.ConnectionState == ConnectionState.Connected)) &&
                    entry.Value.ExpiresAt >= Time.unscaledTime && entry.Value.State.InstanceId == id)
                    return true;
            return false;
        }

        private static ThrowingHookPullMsg ReleaseMessage(int id, int prefab) => new ThrowingHookPullMsg
        {
            Kind = ThrowingHookPullKind.Release, InstanceId = id, PrefabIndex = prefab,
        };

        private static void Report(Exception error) => Plugin.Logger.LogWarning("[ThrowingHooksCompat] " + error);
        private static void Warn(string step, Exception error)
            => Plugin.Logger.ReportError("[ThrowingHooksCompat] Could not " + step, error.InnerException ?? error, ref _faults);
    }

    public sealed partial class ItemSync
    {
        internal bool TryFindThrowingHookTarget(ShipItem item, out int id, out int prefab, bool allowAboard = false)
        {
            id = 0;
            prefab = 0;
            if (item == null || !item.sold || item.nailed || item.held != null || IsOperationDestroying(item) ||
                !_byItem.TryGetValue(item, out var entry) || entry.InstanceId <= 0 ||
                entry.HolderNetId != 0 || entry.InventorySlot >= 0 || _tombstones.Contains(entry.InstanceId) ||
                CrateIdOf(item) != 0 || CargoPortOf(item) >= 0 || IsProxyAttached(item) ||
                (!allowAboard && item.currentActualBoat != null))
                return false;
            var body = item.GetItemRigidbody()?.GetBody();
            if (body == null || (IsHostSession && body.isKinematic) ||
                (IsClientSession && (!_hostIds.Contains(entry.InstanceId) ||
                    (!allowAboard && entry.RemotePose?.Frame == CoordFrame.Boat))))
                return false;
            id = entry.InstanceId;
            prefab = entry.PrefabIndex;
            return true;
        }
    }
}
