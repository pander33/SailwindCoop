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

        private static CoopNet Net => CoopBehaviour.Instance?.Net;
        private static bool Host => Net?.Role == Role.Host;
        private static bool Active => Feature != ModFeatures.None && CoopBehaviour.Instance?.PlayingCoop == true &&
            (Host || (Net.HostModFeatures & Feature) != 0);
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

        private struct PendingMug
        {
            public SoupMugStateMsg Msg;
            public float Time;
        }

        private static readonly Dictionary<int, PendingMug> _pending = new Dictionary<int, PendingMug>();
        private static readonly List<int> _pendingScratch = new List<int>();
        private static float _nextPendingPoll;

        public static void Init()
        {
            IsInstalled = false;
            SyncEnabled = false;
            _usesVittles = false;
            _soupMugType = null;
            _fillMethod = _ladle = null;
            _fFood = _fVit = _fProt = _fHeat = _fSpoil = null;
            _pending.Clear();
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
            _nextPendingPoll = 0f;
            _nextPour = 0;
            AppliedPours.Clear();
        }

        public static void Tick()
        {
            if (_pending.Count == 0 || !Active) return;
            float now = Time.unscaledTime;
            if (now < _nextPendingPoll) return;
            _nextPendingPoll = now + 0.25f;
            _pendingScratch.Clear();
            foreach (var kv in _pending)
            {
                if (now - kv.Value.Time > PendingTimeout || TryApply(kv.Value.Msg))
                    _pendingScratch.Add(kv.Key);
            }
            for (int i = 0; i < _pendingScratch.Count; i++) _pending.Remove(_pendingScratch[i]);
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
                Net.SendMod(new VittlesPourRequestMsg { RequestId = ++_nextPour, PotId = pot.instanceId,
                    MugId = mug.instanceId, Ladle = ladle }, Feature, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[BetterStovesCompat] Vittles pour: " + e.Message); }
            return false;
        }

        internal static void OnVittlesPour(VittlesPourRequestMsg msg, NetPeer peer)
        {
            if (!Host || !Active || (Net.FeaturesOf(peer) & Feature) == 0) return;
            uint actor = Net.PlayerNetIdForPeer(peer);
            if (actor == 0) return;
            try
            {
                if (AppliedPours.TryGet(actor, msg.RequestId, out _)) return;
                var items = ItemSync.Instance;
                if (!(items?.FindByInstanceId(msg.PotId) is ShipItemSoup pot)) return;
                var vessel = items.FindByInstanceId(msg.MugId);
                var method = msg.Ladle ? _ladle : _fillMethod;
                if (method == null || !(msg.Ladle ? vessel is ShipItemSoup : vessel is ShipItemBottle)) return;
                using (var operation = ItemOperationCapture.Begin("Soup pour", false, true, pot, vessel, requiresTarget: true))
                {
                    if (operation == null || !operation.Before.ContainsKey(vessel) ||
                        !AppliedPours.TryBegin(actor, msg.RequestId, null, out _)) return;
                    using (InteractionContext.Begin(InteractionSource.RemoteApply))
                        method.Invoke(null, new object[] { pot, vessel });
                }
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[BetterStovesCompat] Apply Vittles pour: " + e.Message); }
        }

        private static void PostFill(ShipItemBottle __1)
        {
            try
            {
                if (_applying || !Active || __1 == null || !Host) return;
                var msg = Capture(__1);
                if (msg != null)
                    Net.SendMod(msg, Feature, DeliveryMethod.ReliableOrdered);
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
            if (item == null) return false;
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
            if (!Active || msg == null || msg.InstanceId == 0 || Host) return;
            if (!IsFinite(msg.FoodPerUnit) || !IsFinite(msg.VitPerUnit) || !IsFinite(msg.ProtPerUnit) ||
                !IsFinite(msg.Heat) || !IsFinite(msg.Spoil)) return;
            try
            {
                if (!TryApply(msg) && (_pending.ContainsKey(msg.InstanceId) || _pending.Count < MaxPending))
                    _pending[msg.InstanceId] = new PendingMug { Msg = msg, Time = Time.unscaledTime };

            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[BetterStovesCompat] OnRemote: " + e.Message);
            }
        }

        public static void ResyncTo(NetPeer peer)
        {
            if (!Host || !SyncEnabled || peer == null) return;
            if ((Net.FeaturesOf(peer) & Feature) == 0) return;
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
