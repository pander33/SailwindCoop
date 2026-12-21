using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Bootstrap;
using HarmonyLib;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>Shares the committed Sail Emblems paint for each installed sail.</summary>
    internal static class SailCustomizationCompat
    {
        public const string Guid = "fluffyjesus.sailwind.sailemblems";
        public static bool Ready { get; private set; }

        private static CoopNet Net => CoopBehaviour.Instance?.Net;
        private static bool Host => CoopNet.IsP2PHost(Net);
        private static bool Active => Ready && SessionGateway.CanReceiveModState() &&
            (Host || SessionGateway.HasRemoteModFeature(ModFeatures.SailCustomization));

        private static Type _stateType;
        private static MethodInfo _of, _set, _encode, _decode, _key;
        private static FieldInfo _current, _committed, _pending;
        private static readonly Dictionary<string, string> Paint = new Dictionary<string, string>(StringComparer.Ordinal);
        private static readonly Dictionary<string, Sail> Installed = new Dictionary<string, Sail>(StringComparer.Ordinal);
        private static readonly Dictionary<string, string> PreShipyardPaint = new Dictionary<string, string>(StringComparer.Ordinal);
        private static readonly HashSet<string> ApplyPending = new HashSet<string>(StringComparer.Ordinal);
        private static readonly List<string> Applied = new List<string>();
        private static bool _baselined;
        private static bool _inShipyard;
        private static float _remoteRebuildUntil;
        private static float _scanAt;
        private static CoopLog.Repeat _faults;

        public static void OnRemoteHullRebuild() => _remoteRebuildUntil = Time.unscaledTime + 2.5f;

        public static void Init()
        {
            Ready = false;
            if (!Chainloader.PluginInfos.TryGetValue(Guid, out var info) || info.Instance == null) return;
            var asm = info.Instance.GetType().Assembly;
            var emblem = asm.GetType("SailEmblems.SailEmblem", true);
            var store = asm.GetType("SailEmblems.EmblemStore", true);
            _stateType = asm.GetType("SailEmblems.EmblemState", true);
            _of = AccessTools.Method(emblem, "Of", new[] { typeof(Sail), typeof(bool) });
            _set = AccessTools.Method(emblem, "Set", new[] { typeof(Sail), _stateType, typeof(bool) });
            _current = AccessTools.Field(emblem, "State");
            _committed = AccessTools.Field(emblem, "Committed");
            _encode = AccessTools.Method(_stateType, "Encode", Type.EmptyTypes);
            _decode = AccessTools.Method(_stateType, "TryDecode", new[] { typeof(string), _stateType.MakeByRefType() });
            _key = AccessTools.Method(store, "SaveKey", new[] { typeof(Sail) });
            _pending = AccessTools.Field(store, "pending");
            if (_of == null || _set == null || _current?.FieldType != _stateType || _committed?.FieldType != _stateType || _encode == null ||
                _decode == null || _key == null || _pending == null || !typeof(IDictionary).IsAssignableFrom(_pending.FieldType))
                throw new MissingMemberException("Sail Emblems' committed paint contract changed.");
            Ready = true;
            Plugin.Logger.LogInfo("[SailCustomization] Ready for Sail Customization " + info.Metadata.Version);
        }

        public static void Tick()
        {
            if (!Active || CoopBehaviour.Instance?.PlayingCoop != true || Time.unscaledTime < _scanAt) return;
            if (SessionGateway.IsDedicatedActive && CoopBehaviour.Instance?.Dedicated?.HasPublishedWorldSession != true) return;
            if (!Host && !_baselined)
            {
                if (!SessionGateway.IsDedicatedPlaying) return;
                // Catch-up completed without a SailPaint sidecar on WorldServer (fresh world).
                // Mirror Receive(BaselineEnd): strip any stale local Solo paint not present on server.
                _baselined = true;
                if (CoopBehaviour.Instance?.IsInOwnHostedBubbleWorld != true)
                {
                    try
                    {
                        if (_pending.GetValue(null) is IDictionary pending)
                            pending.Clear();
                        Scan();
                        foreach (var key in Installed.Keys)
                            if (!Paint.ContainsKey(key))
                            {
                                Paint[key] = "";
                                ApplyPending.Add(key);
                            }
                        ApplyReceivedPaint();
                    }
                    catch (Exception e) { Warn("seed empty dedicated paint baseline", e); }
                }
            }
            _scanAt = Time.unscaledTime + 0.5f;
            try
            {
                bool inShipyard = GameState.currentShipyard != null;
                var previous = new Dictionary<string, Sail>(Installed, StringComparer.Ordinal);
                Scan();
                if (inShipyard && !_inShipyard)
                {
                    _inShipyard = true;
                    PreShipyardPaint.Clear();
                    foreach (var pair in Installed)
                        PreShipyardPaint[pair.Key] = ReadCommitted(pair.Value);
                }
                else if (!inShipyard && _inShipyard)
                {
                    _inShipyard = false;
                    // If the local player committed new paint while in the shipyard, drop any
                    // older deferred remote paint for those sails so local commits are not undone.
                    // Also prune any sails that were uninstalled during the shipyard visit.
                    foreach (var pair in Installed)
                    {
                        if (!ApplyPending.Contains(pair.Key)) continue;
                        string actual = ReadCommitted(pair.Value);
                        PreShipyardPaint.TryGetValue(pair.Key, out string before);
                        if (actual != (before ?? "")) ApplyPending.Remove(pair.Key);
                    }
                    if (Time.unscaledTime >= _remoteRebuildUntil)
                    {
                        foreach (var key in PreShipyardPaint.Keys)
                            if (!Installed.ContainsKey(key) && !ApplyPending.Contains(key))
                                Paint.Remove(key);
                    }
                    PreShipyardPaint.Clear();
                }

                // Prune uninstalled sails so a new plain sail placed at the same slot later does
                // not inherit a deleted sail's old paint, unless a remote refit is rebuilding the hull.
                bool remoteRebuilding = Time.unscaledTime < _remoteRebuildUntil;
                if (!inShipyard && !remoteRebuilding)
                {
                    foreach (var key in previous.Keys)
                        if (!Installed.ContainsKey(key) && !ApplyPending.Contains(key))
                            Paint.Remove(key);
                }

                ApplyReceivedPaint();
                foreach (var pair in Installed)
                {
                    if (ApplyPending.Contains(pair.Key)) continue;
                    string actual = ReadCommitted(pair.Value);
                    if (!Paint.TryGetValue(pair.Key, out string known))
                    {
                        Paint[pair.Key] = actual;
                        if (SharedPaint(actual).Length != 0) Send(pair.Key, actual);
                        continue;
                    }
                    if (actual == known) continue;

                    // A sail rebuilt by a remote refit must get the last committed paint before it can
                    // report local changes. Keep the editor's preview until the order is closed.
                    if (remoteRebuilding && (!previous.TryGetValue(pair.Key, out var old) || old != pair.Value) &&
                        actual.Length == 0 && known.Length > 0)
                    {
                        ApplyPending.Add(pair.Key);
                        continue;
                    }
                    Paint[pair.Key] = actual;
                    Send(pair.Key, SharedPaint(actual));
                }
            }
            catch (Exception e) { Warn("check committed paint", e); }
        }

        public static void Receive(SailPaintMsg message, NetPeer peer)
        {
            if (!Active) return;
            try
            {
                if (message.BaselineEnd)
                {
                    if (Host) return;
                    if (CoopBehaviour.Instance?.IsInOwnHostedBubbleWorld == true && Paint.Count == 0)
                    {
                        _baselined = true;
                        return;
                    }
                    _baselined = true;
                    if (_pending.GetValue(null) is IDictionary pending)
                        pending.Clear();
                    Scan();
                    foreach (var key in Installed.Keys)
                        if (!Paint.ContainsKey(key))
                        {
                            Paint[key] = "";
                            ApplyPending.Add(key);
                        }
                    ApplyReceivedPaint();
                    return;
                }
                if (Host && !SessionGateway.HasPeerModFeature(ModFeatures.SailCustomization)) return;
                if (message.Key.Length == 0 || SharedPaint(message.Paint) != message.Paint || !TryDecode(message.Paint, out _)) return;
                Paint[message.Key] = message.Paint;
                ApplyPending.Add(message.Key);
                if (Host)
                {
                    Scan();
                    ApplyReceivedPaint();
                    SessionGateway.SendMod(message, ModFeatures.SailCustomization, DeliveryMethod.ReliableOrdered);
                }
            }
            catch (Exception e) { Warn("receive committed paint", e); }
        }

        public static void ResyncTo(NetPeer peer)
        {
            if (!Active || !Host || !SessionGateway.HasPeerModFeature(ModFeatures.SailCustomization)) return;
            try
            {
                var installed = new Dictionary<string, Sail>(StringComparer.Ordinal);
                Scan(installed);
                if (_pending.GetValue(null) is IDictionary pending)
                    foreach (DictionaryEntry item in pending)
                        if (item.Key is string key && !Paint.ContainsKey(key))
                            Paint[key] = Encode(item.Value);
                // A just-rebuilt sail can temporarily be plain. Keep the last authoritative
                // paint if a scan has already established it or a guest's application is pending.
                foreach (var pair in installed)
                    if (!Paint.ContainsKey(pair.Key))
                        Paint[pair.Key] = ReadCommitted(pair.Value);
                foreach (var pair in Paint)
                {
                    string paint = SharedPaint(pair.Value);
                    if (paint.Length != 0) Send(pair.Key, paint, peer);
                }
                peer.Send(new SailPaintMsg { BaselineEnd = true }, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception e) { Warn("send paint baseline", e); }
        }

        public static void Reset()
        {
            Paint.Clear();
            Installed.Clear();
            PreShipyardPaint.Clear();
            ApplyPending.Clear();
            Applied.Clear();
            _baselined = false;
            _inShipyard = false;
            _remoteRebuildUntil = 0f;
            _scanAt = 0f;
        }

        private static void Scan() => Scan(Installed);

        private static void Scan(Dictionary<string, Sail> installed)
        {
            installed.Clear();
            foreach (var sail in UnityEngine.Object.FindObjectsOfType<Sail>())
                if (sail != null && sail.IsInstalled() && _key.Invoke(null, new object[] { sail }) is string key &&
                    key.Length > 0 && key.Length <= SailPaintMsg.MaxKeyLength)
                    installed[key] = sail;
        }

        private static void ApplyReceivedPaint()
        {
            if (GameState.currentShipyard != null) return;
            Applied.Clear();
            var pending = _pending.GetValue(null) as IDictionary;
            foreach (string key in ApplyPending)
            {
                string paint = Paint[key];
                if (Installed.TryGetValue(key, out var sail))
                {
                    if (ReadCommitted(sail) != paint) Apply(sail, paint);
                    pending?.Remove(key);
                }
                else if (pending != null && TryDecode(paint, out var state))
                {
                    if (paint.Length == 0) pending.Remove(key);
                    else pending[key] = state;
                }
                else continue;
                Applied.Add(key);
            }
            foreach (string key in Applied) ApplyPending.Remove(key);
        }

        private static bool TryDecode(string paint, out object state)
        {
            if (paint.Length == 0)
            {
                state = Activator.CreateInstance(_stateType);
                return true;
            }
            var args = new object[] { paint, null };
            bool ok = (bool)_decode.Invoke(null, args);
            state = args[1];
            return ok;
        }

        private static string ReadCommitted(Sail sail)
        {
            var emblem = _of.Invoke(null, new object[] { sail, false }) as UnityEngine.Object;
            if (emblem == null) return "";
            var field = GameState.currentShipyard != null ? _committed : _current;
            return Encode(field.GetValue(emblem));
        }

        private static string Encode(object state)
        {
            var paint = state == null ? "" : (string)_encode.Invoke(state, null) ?? "";
            return paint.Length <= SailPaintMsg.MaxPaintLength ? paint : "";
        }

        private static string SharedPaint(string paint)
            => paint.StartsWith("e:custom/", StringComparison.Ordinal) || paint.StartsWith("p:custom/", StringComparison.Ordinal)
                ? "" : paint;

        private static void Apply(Sail sail, string paint)
        {
            if (!TryDecode(paint, out var state)) return;
            _set.Invoke(null, new[] { (object)sail, state, false });
            var emblem = _of.Invoke(null, new object[] { sail, false }) as UnityEngine.Object;
            if (emblem != null) _committed.SetValue(emblem, state);
        }

        private static void Send(string key, string paint, NetPeer peer = null)
        {
            var msg = new SailPaintMsg { Key = key, Paint = paint };
            if (peer != null) peer.Send(msg, DeliveryMethod.ReliableOrdered);
            else SessionGateway.SendMod(msg, ModFeatures.SailCustomization, DeliveryMethod.ReliableOrdered);
        }

        private static void Warn(string step, Exception e)
            => Plugin.Logger.ReportError("[SailCustomization] Could not " + step, e.InnerException ?? e, ref _faults);
    }
}
