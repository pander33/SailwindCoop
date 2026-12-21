using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// BetterStoves (com.dixiecapt.sailwind.betterstoves) attaches a custom SoupMug component
    /// (foodPerUnit, vitPerUnit, protPerUnit, heat, spoil) when ladling soup into a mug
    /// (ShipItemBottle, amount == 16). Sync those 5 floats so every peer gets full nutrition,
    /// temperature, steam, and spoilage on shared soup mugs.
    /// </summary>
    public static class BetterStovesCompat
    {
        public const string Guid = "com.dixiecapt.sailwind.betterstoves";
        internal const string VittlesGuid = "com.dixiecapt.sailwind.vittles";
        private const string AssemblyName = "BetterStoves";
        private const int MaxPending = 64;
        private const float PendingTimeout = 15f;
        private const int MaxWaitingPours = 64;
        private const float PourRetryInterval = 0.1f;
        private const float WaitingPourTimeoutSeconds = 5f;

        private static CoopNet Net => CoopBehaviour.Instance?.Net;
        private static bool Host => SessionGateway.IsHostOrBubbleLeader();
        private static bool Active => Feature != ModFeatures.None && SessionGateway.CanReceiveModState() &&
            (Host || SessionGateway.HasRemoteModFeature(Feature));
        internal static ModFeatures Feature => !SyncEnabled || (_usesVittles && !VittlesCompat.Ready)
            ? ModFeatures.None : _usesVittles ? ModFeatures.VittlesSoup : ModFeatures.BetterStoves;

        public static bool IsInstalled { get; private set; }
        public static bool SyncEnabled { get; private set; }

        private static Type _soupMugType;
        private static MethodInfo _fillMethod, _ladle;
        private static FieldInfo _fFood, _fVit, _fProt, _fHeat, _fSpoil;
        private static bool _applying;
        private static bool _usesVittles;
        private static uint _nextPour;
        private static readonly OperationLedger<object> AppliedPours = new OperationLedger<object>();

        private sealed class WaitingPour
        {
            public uint Actor;
            public VittlesPourRequestMsg Msg;
            public float Waited;
        }

        private static readonly PendingItemStateQueue<SoupMugStateMsg> _pending =
            new PendingItemStateQueue<SoupMugStateMsg>(MaxPending, PendingTimeout);
        private static readonly Dictionary<ulong, WaitingPour> _waitingPours = new Dictionary<ulong, WaitingPour>();
        private static readonly List<WaitingPour> _waitingPourScratch = new List<WaitingPour>();
        private static float _nextPendingPoll;
        private static float _nextPourRetry;

        public static void Init()
        {
            IsInstalled = false;
            SyncEnabled = false;
            _usesVittles = false;
            _soupMugType = null;
            _fillMethod = _ladle = null;
            _fFood = _fVit = _fProt = _fHeat = _fSpoil = null;
            _pending.Clear();
            _waitingPours.Clear();
            _waitingPourScratch.Clear();
            try
            {
                if (!BepInEx.Bootstrap.Chainloader.PluginInfos.TryGetValue(Guid, out var info) || info == null)
                    return;
                IsInstalled = true;
                var asm = info.Instance != null ? info.Instance.GetType().Assembly : null;
                asm = asm ?? AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == AssemblyName);
                var range = asm?.GetType("BetterStoves.GalleyRangePlugin");
                if (range != null) _ladle = AccessTools.Method(range, "Ladle", new[] { typeof(ShipItemSoup), typeof(ShipItemSoup) });
                if (BepInEx.Bootstrap.Chainloader.PluginInfos.TryGetValue(VittlesGuid, out var vittles) &&
                    vittles?.Instance != null && vittles.Instance.enabled)
                {
                    _usesVittles = true;
                    _soupMugType = vittles.Instance.GetType().Assembly.GetType("Vittles.SoupMug");
                }
                else _soupMugType = asm?.GetType("BetterStoves.SoupMug");
                if (_soupMugType != null)
                {
                    _fillMethod = AccessTools.Method(_soupMugType, "Fill", new[] { typeof(ShipItemSoup), typeof(ShipItemBottle) });
                    _fFood = AccessTools.Field(_soupMugType, "foodPerUnit");
                    _fVit = AccessTools.Field(_soupMugType, "vitPerUnit");
                    _fProt = AccessTools.Field(_soupMugType, "protPerUnit");
                    _fHeat = AccessTools.Field(_soupMugType, "heat");
                    _fSpoil = AccessTools.Field(_soupMugType, "spoil");
                }
                SyncEnabled = _fillMethod?.IsStatic == true && _fillMethod.ReturnType == typeof(void) &&
                    _fFood?.FieldType == typeof(float) && _fVit?.FieldType == typeof(float) &&
                    _fProt?.FieldType == typeof(float) && _fHeat?.FieldType == typeof(float) && _fSpoil?.FieldType == typeof(float);
                if (SyncEnabled)
                    Plugin.Logger.LogInfo("[BetterStovesCompat] BetterStoves detected; SoupMug sync enabled.");
                else
                    Plugin.Logger.LogWarning("[BetterStovesCompat] BetterStoves detected, but SoupMug members did not resolve.");
            }
            catch (Exception e)
            {
                SyncEnabled = false;
                Plugin.Logger.LogWarning("[BetterStovesCompat] Detection threw: " + e.Message);
            }
        }

        public static void ApplyPatches(Harmony harmony)
        {
            if (!SyncEnabled || _fillMethod == null) return;
            try
            {
                harmony.Patch(_fillMethod,
                    prefix: new HarmonyMethod(typeof(BetterStovesCompat), nameof(BeforeMugFill)),
                    postfix: new HarmonyMethod(typeof(BetterStovesCompat), nameof(PostFill)));
                if (_ladle != null)
                    harmony.Patch(_ladle, prefix: new HarmonyMethod(typeof(BetterStovesCompat), nameof(BeforeLadle)));
            }
            catch (Exception e)
            {
                SyncEnabled = false;
                Plugin.Logger.LogWarning("[BetterStovesCompat] Patching threw: " + e.Message);
            }
        }

        public static void Reset()
        {
            _applying = false;
            _pending.Clear();
            _waitingPours.Clear();
            _waitingPourScratch.Clear();
            _nextPendingPoll = 0f;
            _nextPourRetry = 0f;
            _nextPour = 0;
            AppliedPours.Clear();
            BetterStovesDoorCompat.Reset();
        }

        internal static void OnAuthorityChanged()
        {
            _waitingPours.Clear();
            _waitingPourScratch.Clear();
            _nextPourRetry = 0f;
            _nextPendingPoll = 0f;
        }

        internal static void ClearPending(int instanceId) => _pending.Remove(instanceId);

        internal static void ForgetActor(uint actor)
        {
            if (actor != 0 && _waitingPours.Count != 0)
                ItemOperationWaiting.RemoveActor(_waitingPours, actor);
        }

        public static void Tick() => Tick(Time.deltaTime);

        public static void Tick(float dt)
        {
            if (!Active) return;
            if (Host)
                TickWaitingPours(dt);
            if (_pending.Count == 0) return;
            float now = Time.unscaledTime;
            if (now < _nextPendingPoll) return;
            _nextPendingPoll = now + 0.25f;
            _pending.Drain(now, TryApply);
        }

        private static bool IsFinite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);

        private static bool BeforeMugFill(ShipItemSoup __0, ShipItemBottle __1) => ForwardPour(__0, __1, false);
        private static bool BeforeLadle(ShipItemSoup __0, ShipItemSoup __1) => ForwardPour(__0, __1, true);

        private static bool ForwardPour(ShipItemSoup source, ShipItem vessel, bool ladle)
        {
            if (!Active || Host) return true;
            try
            {
                var items = ItemSync.Instance;
                if (items == null || !items.IsRemoteSimulationItem(source) || !items.IsRemoteSimulationItem(vessel))
                {
                    CoopBehaviour.Notice("Both vessels must be shared before pouring.");
                    return false;
                }
                var pot = source.GetComponent<SaveablePrefab>();
                var mug = vessel.GetComponent<SaveablePrefab>();
                if (pot == null || mug == null) return false;
                items.PrepareHostItemAction(source, vessel);
                SessionGateway.SendMod(new VittlesPourRequestMsg { RequestId = ++_nextPour, PotId = pot.instanceId,
                    MugId = mug.instanceId, Ladle = ladle }, Feature, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[BetterStovesCompat] Vittles pour: " + e.Message); }
            return false;
        }

        internal static void OnVittlesPour(VittlesPourRequestMsg msg, NetPeer peer)
        {
            if (!Host || !Active || !SessionGateway.HasPeerModFeature(Feature)) return;
            uint actor = SessionGateway.SenderNetId();
            if (actor == 0 || AppliedPours.TryGet(actor, msg.RequestId, out _)) return;
            ulong key = ((ulong)actor << 32) | msg.RequestId;
            if (_waitingPours.TryGetValue(key, out var queued)) msg = queued.Msg;
            if (TryExecutePour(actor, key, msg, out string unavailable))
            {
                _waitingPours.Remove(key);
                return;
            }
            if (unavailable != null)
            {
                FinishUnavailablePour(actor, key, msg, unavailable);
                return;
            }
            if (!_waitingPours.ContainsKey(key) && _waitingPours.Count >= MaxWaitingPours)
            {
                FinishUnavailablePour(actor, key, msg, "Too many pour requests are waiting on the host.");
                return;
            }
            if (!_waitingPours.ContainsKey(key))
                _waitingPours[key] = new WaitingPour { Actor = actor, Msg = msg, Waited = 0f };
        }

        private static void TickWaitingPours(float dt)
        {
            if (_waitingPours.Count == 0) return;
            bool unpaused = Time.timeScale > 0f && !GameState.currentlyLoading;
            if (unpaused && dt > 0f)
                foreach (var entry in _waitingPours.Values)
                    if (entry != null) entry.Waited += dt;
            float now = Time.unscaledTime;
            if (now < _nextPourRetry) return;
            _nextPourRetry = now + PourRetryInterval;
            _waitingPourScratch.Clear();
            _waitingPourScratch.AddRange(_waitingPours.Values);
            try
            {
                for (int i = 0; i < _waitingPourScratch.Count; i++)
                {
                    var waiting = _waitingPourScratch[i];
                    if (waiting?.Msg == null) continue;
                    ulong key = ((ulong)waiting.Actor << 32) | waiting.Msg.RequestId;
                    if (!_waitingPours.ContainsKey(key)) continue;
                    if (TryExecutePour(waiting.Actor, key, waiting.Msg, out string unavailable))
                    {
                        _waitingPours.Remove(key);
                        continue;
                    }
                    if (unavailable != null)
                    {
                        FinishUnavailablePour(waiting.Actor, key, waiting.Msg, unavailable);
                        continue;
                    }
                    if (unpaused && waiting.Waited >= WaitingPourTimeoutSeconds)
                        FinishUnavailablePour(waiting.Actor, key, waiting.Msg, "Both vessels must be loaded on the host before pouring.");
                }
            }
            finally { _waitingPourScratch.Clear(); }
        }

        private static void FinishUnavailablePour(uint actor, ulong key, VittlesPourRequestMsg msg, string reason)
        {
            _waitingPours.Remove(key);
            if (!AppliedPours.TryBegin(actor, msg.RequestId, null, out _)) return;
            ItemSync.Instance?.BroadcastCurrentState(msg.PotId);
            ItemSync.Instance?.BroadcastCurrentState(msg.MugId);
            if (!string.IsNullOrEmpty(reason))
                SessionGateway.Send(new GameplayNoticeMsg
                {
                    Kind = GameplayNoticeKind.ActionUnavailable,
                    ActorNetId = actor,
                    Detail = reason,
                }, DeliveryMethod.ReliableOrdered);
        }

        private static bool TryExecutePour(uint actor, ulong key, VittlesPourRequestMsg msg, out string unavailable)
        {
            unavailable = null;
            try
            {
                var items = ItemSync.Instance;
                if (items == null) return false;
                if (items.IsTombstoned(msg.PotId) || items.IsTombstoned(msg.MugId))
                {
                    unavailable = "That vessel was already removed.";
                    return false;
                }
                var sourceItem = items.ResolveHostItem(msg.PotId);
                var vessel = items.ResolveHostItem(msg.MugId);
                if (sourceItem == null || vessel == null) return false;
                var method = msg.Ladle ? _ladle : _fillMethod;
                if (method == null || !(sourceItem is ShipItemSoup pot) ||
                    !(msg.Ladle ? vessel is ShipItemSoup : vessel is ShipItemBottle))
                {
                    unavailable = "That pour is unavailable on the host.";
                    return false;
                }
                using (var operation = ItemOperationCapture.Begin("Soup pour", false, true, pot, vessel, requiresTarget: true))
                {
                    if (operation == null || !operation.Before.ContainsKey(vessel)) return false;
                    if (!AppliedPours.TryBegin(actor, msg.RequestId, null, out _)) return true;
                    _waitingPours.Remove(key);
                    using (InteractionContext.Begin(InteractionSource.RemoteApply))
                        method.Invoke(null, new object[] { pot, vessel });
                    return true;
                }
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[BetterStovesCompat] Apply Vittles pour: " + e.Message);
                unavailable = "Soup pour failed on the host.";
                return false;
            }
        }

        private static void PostFill(ShipItemBottle __1)
        {
            try
            {
                if (_applying || !Active || __1 == null || !Host) return;
                var msg = Capture(__1);
                if (msg != null)
                    SessionGateway.SendMod(msg, Feature, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[BetterStovesCompat] PostFill: " + e.Message);
            }
        }

        private static SoupMugStateMsg Capture(ShipItemBottle mug)
        {
            var sp = mug.GetComponent<SaveablePrefab>();
            if (sp == null || sp.instanceId == 0) return null;
            var comp = mug.GetComponent(_soupMugType);
            if (comp == null) return null;
            return new SoupMugStateMsg
            {
                InstanceId = sp.instanceId,
                FoodPerUnit = (float)_fFood.GetValue(comp),
                VitPerUnit = (float)_fVit.GetValue(comp),
                ProtPerUnit = (float)_fProt.GetValue(comp),
                Heat = (float)_fHeat.GetValue(comp),
                Spoil = (float)_fSpoil.GetValue(comp),
            };
        }

        private static bool TryApply(SoupMugStateMsg msg)
        {
            var item = ItemSync.Instance?.FindByInstanceId(msg.InstanceId) as ShipItemBottle;
            // SoupMug.Update destroys the component if health <= 0 or amount != 16; wait until the
            // mug's soup volume arrives via ItemSync before attaching or updating SoupMug.
            if (item == null || item.health <= 0f || Mathf.RoundToInt(item.amount) != 16) return false;
            _applying = true;
            try
            {
                var comp = item.GetComponent(_soupMugType) ?? item.gameObject.AddComponent(_soupMugType);
                _fFood.SetValue(comp, msg.FoodPerUnit);
                _fVit.SetValue(comp, msg.VitPerUnit);
                _fProt.SetValue(comp, msg.ProtPerUnit);
                _fHeat.SetValue(comp, msg.Heat);
                _fSpoil.SetValue(comp, msg.Spoil);
                try { item.UpdateLookText(); } catch { }
            }
            finally { _applying = false; }
            return true;
        }

        public static void OnRemote(SoupMugStateMsg msg, NetPeer fromPeer)
        {
            bool serverPush = SessionGateway.IsDedicatedCatchingUp || SessionGateway.IsServerPushInDedicated(fromPeer);
            if (!Active || msg == null || msg.InstanceId == 0 || (Host && !serverPush)) return;
            if (!IsFinite(msg.FoodPerUnit) || !IsFinite(msg.VitPerUnit) || !IsFinite(msg.ProtPerUnit) ||
                !IsFinite(msg.Heat) || !IsFinite(msg.Spoil)) return;
            try
            {
                int before = _pending.Count;
                _pending.Receive(msg.InstanceId, msg, Time.unscaledTime, TryApply);
                if (before == 0 && _pending.Count > 0) _nextPendingPoll = 0f;
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[BetterStovesCompat] OnRemote: " + e.Message);
            }
        }

        public static void ResyncTo(NetPeer peer)
        {
            if (!CoopNet.IsP2PHost(Net) || !SyncEnabled || peer == null) return;
            if (!SessionGateway.HasPeerModFeature(Feature)) return;
            try
            {
                foreach (var comp in UnityEngine.Object.FindObjectsOfType(_soupMugType))
                {
                    var mb = comp as MonoBehaviour;
                    var mug = mb != null ? mb.GetComponent<ShipItemBottle>() : null;
                    if (mug == null) continue;
                    var msg = Capture(mug);
                    if (msg != null) peer.Send(msg, DeliveryMethod.ReliableOrdered);
                }
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[BetterStovesCompat] ResyncTo: " + e.Message);
            }
        }
    }
}
