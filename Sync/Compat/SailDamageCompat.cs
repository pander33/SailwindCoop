using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using LiteNetLib;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Synchronizes sail damage and repairs for Sail Damage 1.0.5 by FluffyJesus / Кэп.
    /// The host simulates wear. Peers identify sails by save key so a replacement sail created at the shipyard
    /// inherits its recorded damage. A paid repair is published separately when Mend runs.
    /// </summary>
    public static class SailDamageCompat
    {
        public const string Guid = "kap.saildamage";
        private const string AssemblyName = "SailDamage";

        private const float ScanInterval = 0.5f;
        private const float RefreshInterval = 1f;
        // Batch small overload increments while the sail continues taking damage.
        private const float SendStep = 0.01f;
        private const float Same = 0.0001f;

        private static CoopNet Net => CoopBehaviour.Instance?.Net;
        private static bool Host => SessionGateway.IsHostOrBubbleLeader();
        private static bool Active => SyncEnabled && SessionGateway.CanReceiveModState() &&
            (Host || SessionGateway.HasRemoteModFeature(ModFeatures.SailDamage));

        public static bool IsInstalled { get; private set; }
        public static bool SyncEnabled { get; private set; }

        private static Type _modelType;
        private static FieldInfo _instance;      // internal static DamageModel Instance
        private static FieldInfo _pending;       // private Dictionary<string, float[]> pending
        private static MethodInfo _snapshot;     // internal float[] Snapshot(Sail), null for a whole sail
        private static MethodInfo _restore;      // internal void Restore(Sail, float[])
        private static MethodInfo _mend;         // internal void Mend(Sail)
        private static MethodInfo _deserialize;  // internal void Deserialize(string)
        private static MethodInfo _saveKey;      // internal static string SaveKey(Sail)
        private static readonly List<MethodInfo> _accrual = new List<MethodInfo>();
        private static MethodInfo _sew;          // SailMending: internal static float Sew(Sail, ShipItemSailcloth, float, string)

        // Collect sailcloth consumption between scans to avoid sending a quantity update every sewing frame.
        private static readonly HashSet<ShipItem> _sewnBolts = new HashSet<ShipItem>();

        private static bool _applying;
        // Wait for the host snapshot before publishing changes from a guest's sails.
        private static bool _baselined;
        private static SailDamageMsg _pendingBaseline;

        // Damage last synchronized by save key. Missing keys mean intact on guests and unobserved on the host.
        private static readonly Dictionary<string, float[]> _synced = new Dictionary<string, float[]>();
        private static readonly Dictionary<string, SailRepairQueue> _repairs = new Dictionary<string, SailRepairQueue>();
        private static readonly HashSet<Sail> _known = new HashSet<Sail>();
        // Keep the previous sample so a final sub-threshold change can be sent when wear stops.
        private static readonly Dictionary<string, float[]> _lastScan = new Dictionary<string, float[]>();
        private static Sail[] _sails = new Sail[0];
        private static float _nextScan, _nextRefresh;
        private static readonly float[] Whole = new float[6];

        public static void Init()
        {
            IsInstalled = false;
            SyncEnabled = false;
            try
            {
                if (!BepInEx.Bootstrap.Chainloader.PluginInfos.TryGetValue(Guid, out var info) || info == null)
                {
                    Plugin.Logger.LogInfo("[SailDmgCompat] Sail Damage not installed.");
                    return;
                }
                IsInstalled = true;
                string version = info.Metadata.Version.ToString();

                var asm = info.Instance != null ? info.Instance.GetType().Assembly : null;
                asm = asm ?? AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == AssemblyName);
                _modelType = asm?.GetType("SailDamage.DamageModel");
                var mendingType = asm?.GetType("SailDamage.SailMending");
                _sew = mendingType != null ? AccessTools.Method(mendingType, "Sew") : null;

                if (_modelType != null)
                {
                    _instance = AccessTools.Field(_modelType, "Instance");
                    _pending = AccessTools.Field(_modelType, "pending");
                    _snapshot = AccessTools.Method(_modelType, "Snapshot", new[] { typeof(Sail) });
                    _restore = AccessTools.Method(_modelType, "Restore", new[] { typeof(Sail), typeof(float[]) });
                    _mend = AccessTools.Method(_modelType, "Mend", new[] { typeof(Sail) });
                    _deserialize = AccessTools.Method(_modelType, "Deserialize", new[] { typeof(string) });
                    _saveKey = AccessTools.Method(_modelType, "SaveKey", new[] { typeof(Sail) });
                    _accrual.Clear();
                    foreach (var name in new[] { "CheckSwingHit", "ApplyOverload", "ApplyStuddingOverload" })
                    {
                        var m = AccessTools.Method(_modelType, name, new[] { typeof(Sail) });
                        if (m != null) _accrual.Add(m);
                    }
                }

                SyncEnabled = _instance != null && _pending != null && _snapshot != null && _restore != null && _mend != null
                              && _deserialize != null && _saveKey != null && _accrual.Count == 3
                              && _pending.FieldType == typeof(Dictionary<string, float[]>);
                if (SyncEnabled)
                    Plugin.Logger.LogInfo($"[SailDmgCompat] Sail Damage v{version} detected; the host's sail damage is shared with the crew.");
                else
                    Plugin.Logger.LogWarning($"[SailDmgCompat] Sail Damage v{version} detected, but its members did not resolve. " +
                        "Sail damage sync disabled, so each crewmate's sails will tear on their own. Check for a Sailwind Co-op update.");
            }
            catch (Exception e)
            {
                SyncEnabled = false;
                Plugin.Logger.LogWarning("[SailDmgCompat] Detection threw. Sail damage sync disabled. " + e);
            }
        }

        public static void ApplyPatches(HarmonyLib.Harmony harmony)
        {
            if (!SyncEnabled) return;
            try
            {
                foreach (var m in _accrual)
                    harmony.Patch(m, prefix: new HarmonyMethod(typeof(SailDamageCompat), nameof(AccrualPrefix)));
                harmony.Patch(_mend, postfix: new HarmonyMethod(typeof(SailDamageCompat), nameof(MendPostfix)));
                if (_sew != null)
                    harmony.Patch(_sew, postfix: new HarmonyMethod(typeof(SailDamageCompat), nameof(SewPostfix)));
                else
                    Plugin.Logger.LogWarning("[SailDmgCompat] SailMending.Sew not found; a bolt of sailcloth will not show what was used of it to the crew.");
            }
            catch (Exception e)
            {
                SyncEnabled = false;
                Plugin.Logger.LogWarning("[SailDmgCompat] Patching threw. Sail damage sync disabled. " + e);
            }
        }

        public static void OnAuthorityChanged()
        {
            _known.Clear();
            _lastScan.Clear();
            _repairs.Clear();
            _nextScan = _nextRefresh = 0f;
        }

        public static void Reset()
        {
            _synced.Clear();
            _repairs.Clear();
            _known.Clear();
            _lastScan.Clear();
            _sewnBolts.Clear();
            _sails = new Sail[0];
            _baselined = false;
            _pendingBaseline = null;
            _applying = false;
            _nextScan = _nextRefresh = 0f;
        }

        private static object Model => _instance.GetValue(null);

        // Damage accrual runs on the authoritative peer.
        private static bool AccrualPrefix()
        {
            if (!SyncEnabled) return true;
            if (SessionGateway.IsDedicatedActive) return Host;
            return !Active || Host;
        }

        private static void Report(Exception error) => Plugin.Logger.LogWarning("[SailDmgCompat] " + error.Message);

        private static void MendPostfix(Sail sail)
        {
            if (Active) PatchGuard.Run(() => OnMend(sail), Report);
        }

        private static void OnMend(Sail sail)
        {
            if (!SyncEnabled || !Active || _applying || sail == null) return;
            if (SessionGateway.IsDedicatedActive && CoopBehaviour.Instance?.Dedicated?.HasPublishedWorldSession != true) return;
            if (!Host && !_baselined) return;
            string key = Key(sail);
            if (key == null) return;
            _known.Add(sail);
            if (Host)
            {
                _synced[key] = Whole;
                Send(false, new List<SailDamageEntry> { new SailDamageEntry { Key = key, Values = Whole } });
            }
            else
            {
                var repair = RepairFor(key);
                repair.Mend(Snap(sail));
                if (repair.TrySend(false, Time.unscaledTime, out var values, out bool mend))
                    Send(false, new List<SailDamageEntry> { new SailDamageEntry { Key = key, Values = values, Mend = mend } });
            }
        }

        private static void SewPostfix(ShipItem cloth)
        {
            try
            {
                if (Active && cloth != null) _sewnBolts.Add(cloth);
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[SailDmgCompat] SewPostfix: " + e.Message); }
        }

        // Periodic damage sampling

        /// <summary>Sample sail state during the item update.</summary>
        public static void Tick()
        {
            if (!SyncEnabled || !Active) return;
            try
            {
                if (Model == null) return;
                if (_pendingBaseline != null)
                {
                    var pb = _pendingBaseline;
                    _pendingBaseline = null;
                    OnRemote(pb, null);
                }
                if (SessionGateway.IsDedicatedActive && CoopBehaviour.Instance?.Dedicated?.HasPublishedWorldSession != true) return;
                if (!_baselined && SessionGateway.IsDedicatedPlaying)
                {
                    // Catch-up finished without a SailDamage sidecar (fresh world). Clear stale
                    // local Solo DamageModel/pending so it can never leak onto WorldServer.
                    _baselined = true;
                    if (CoopBehaviour.Instance?.IsInOwnHostedBubbleWorld != true)
                    {
                        _applying = true;
                        try { _deserialize.Invoke(Model, new object[] { "" }); }
                        finally { _applying = false; }
                        _repairs.Clear();
                        _known.Clear();
                        _lastScan.Clear();
                        foreach (var pair in SailsByKey())
                        {
                            if (_synced.TryGetValue(pair.Key, out var syncedVal))
                            {
                                if (Differs(Snap(pair.Value), syncedVal, Same)) Apply(pair.Value, syncedVal);
                            }
                            else if (Differs(Snap(pair.Value), Whole, Same))
                            {
                                Apply(pair.Value, Whole);
                            }
                        }
                    }
                }
                if (!Host && !_baselined) return;
                float now = Time.unscaledTime;
                if (now < _nextScan) return;
                _nextScan = now + ScanInterval;
                if (_sewnBolts.Count > 0)
                {
                    // Item sync already publishes destruction of a fully consumed sailcloth bolt.
                    foreach (var bolt in _sewnBolts)
                        if (bolt != null) ItemSync.Instance?.NotifyItemStateChanged(bolt, "sailcloth used");
                    _sewnBolts.Clear();
                }
                if (now >= _nextRefresh)
                {
                    _nextRefresh = now + RefreshInterval;
                    _sails = UnityEngine.Object.FindObjectsOfType<Sail>();
                    _known.RemoveWhere(sail => sail == null);
                }

                List<SailDamageEntry> changed = null;
                foreach (var sail in _sails)
                {
                    if (sail == null) continue;
                    string key = Key(sail);
                    if (key == null) continue;
                    float[] snap = Snap(sail);
                    if (!Host)
                    {
                        var repair = RepairFor(key);
                        if (_known.Add(sail)) ShowRepair(sail, snap, repair);
                        else repair.Observe(snap);

                        var queued = repair.Queued;
                        bool repairSettled = _lastScan.TryGetValue(key, out var previousDelta) && !Differs(queued, previousDelta, Same);
                        _lastScan[key] = (float[])queued.Clone();
                        bool sendDelta = Differs(queued, Whole, SendStep) || (repairSettled && Differs(queued, Whole, Same));
                        if (repair.TrySend(sendDelta, now, out var values, out bool mend))
                            (changed ?? (changed = new List<SailDamageEntry>())).Add(
                                new SailDamageEntry { Key = key, Values = values, Mend = mend });
                        continue;
                    }
                    bool hasSynced = _synced.TryGetValue(key, out var synced);

                    if (_known.Add(sail))
                    {
                        // Seed previously unknown keys from the host sail on its first scan.
                        if (!hasSynced) { _synced[key] = snap; continue; }
                        if (Differs(snap, synced, Same)) Apply(sail, synced);
                        continue;
                    }

                    var reference = hasSynced ? synced : Whole;
                    bool settled = _lastScan.TryGetValue(key, out var previous) && !Differs(snap, previous, Same);
                    _lastScan[key] = snap;
                    if (!Worth(snap, reference) && !(settled && Differs(snap, reference, Same))) continue;
                    _synced[key] = snap;
                    (changed ?? (changed = new List<SailDamageEntry>())).Add(new SailDamageEntry
                    {
                        Key = key, Values = snap,
                    });
                }

                if (changed != null) Send(false, changed);
            }
            catch (Exception e)
            {
                PatchGuard.Fail(Report, e);
            }
        }

        /// <summary>Send the joiner stored sail damage, including records for boats outside the host's loaded area.</summary>
        public static void ResyncTo(NetPeer peer)
        {
            if (!Active || !CoopNet.IsP2PHost(Net) || Model == null || !SessionGateway.HasPeerModFeature(ModFeatures.SailDamage)) return;
            var entries = new List<SailDamageEntry>();
            var seen = new HashSet<string>();
            foreach (var sail in UnityEngine.Object.FindObjectsOfType<Sail>())
            {
                string key = Key(sail);
                if (key == null || !seen.Add(key)) continue;
                float[] snap = Snap(sail);
                if (Differs(snap, Whole, Same)) entries.Add(new SailDamageEntry { Key = key, Values = snap });
            }
            if (_pending.GetValue(Model) is Dictionary<string, float[]> pending)
                foreach (var kvp in pending)
                    if (seen.Add(kvp.Key) && kvp.Value != null && kvp.Value.Length >= 6)
                        entries.Add(new SailDamageEntry { Key = kvp.Key, Values = kvp.Value });

            var packet = new SailDamageMsg { ReplaceAll = true, Entries = entries.ToArray() };
            peer.Send(packet, DeliveryMethod.ReliableOrdered);

        }

        // Applying incoming damage

        public static void OnRemote(SailDamageMsg packet, NetPeer sender)
        {
            if (!Active || packet == null) return;
            try
            {
                if (Model == null)
                {
                    if (packet.ReplaceAll)
                        _pendingBaseline = packet;
                    return;
                }

                bool serverPush = SessionGateway.IsDedicatedCatchingUp || SessionGateway.IsServerPushInDedicated(sender);
                bool replaceBaseline = packet.ReplaceAll && (serverPush || !Host);
                if (Host && !replaceBaseline && !serverPush)
                {
                    if (packet.ReplaceAll || packet.RepairAck || !SessionGateway.HasPeerModFeature(ModFeatures.SailDamage)) return;
                }
                else if (packet.ReplaceAll)
                {
                    if ((packet.Entries == null || packet.Entries.Length == 0) &&
                        CoopBehaviour.Instance?.IsInOwnHostedBubbleWorld == true)
                    {
                        _baselined = true;
                        return;
                    }
                    // Replace the guest's saved damage with the incoming baseline.
                    _applying = true;
                    try { _deserialize.Invoke(Model, new object[] { "" }); }
                    finally { _applying = false; }
                    _synced.Clear();
                    _repairs.Clear();
                    _known.Clear();
                    _lastScan.Clear();
                    _baselined = true;
                    var entryKeys = new HashSet<string>(StringComparer.Ordinal);
                    if (packet.Entries != null)
                        foreach (var e in packet.Entries)
                            if (e != null && !string.IsNullOrEmpty(e.Key)) entryKeys.Add(e.Key);
                    foreach (var pair in SailsByKey())
                        if (!entryKeys.Contains(pair.Key) && Differs(Snap(pair.Value), Whole, Same))
                            Apply(pair.Value, Whole);
                }

                if (packet.Entries == null) return;
                Dictionary<string, Sail> byKey = null;
                bool actingAsHost = Host && !replaceBaseline && !serverPush;
                var applied = actingAsHost ? new List<SailDamageEntry>() : null;
                foreach (var entry in packet.Entries)
                {
                    if (entry == null || entry.Key == null || entry.Values == null || entry.Values.Length < 6) continue;
                    bool finite = true;
                    for (int j = 0; j < 6; j++)
                    {
                        float v = entry.Values[j];
                        if (float.IsNaN(v) || float.IsInfinity(v) || v < 0f || v > 1f)
                        {
                            finite = false;
                            break;
                        }
                    }
                    if (!finite) continue;

                    if (byKey == null) byKey = SailsByKey();
                    byKey.TryGetValue(entry.Key, out var sail);
                    if (actingAsHost)
                    {
                        float[] authoritative;
                        if (sail != null)
                        {
                            var current = Snap(sail);
                            var repaired = entry.Mend ? Whole : AddDelta(current, entry.Values);
                            if (entry.Mend || Differs(current, repaired, Same)) Apply(sail, repaired);
                            authoritative = Snap(sail);
                            _known.Add(sail);
                        }
                        else
                        {
                            var pending = (Dictionary<string, float[]>)_pending.GetValue(Model);
                            if (pending == null || !pending.TryGetValue(entry.Key, out var current))
                                current = _synced.TryGetValue(entry.Key, out var last) ? last : Whole;
                            authoritative = entry.Mend ? Whole : AddDelta(current, entry.Values);
                            if (pending != null) pending[entry.Key] = authoritative;
                        }
                        _synced[entry.Key] = authoritative;
                        applied.Add(new SailDamageEntry { Key = entry.Key, Values = authoritative });
                    }
                    else
                    {
                        var repair = RepairFor(entry.Key);
                        if (sail != null)
                        {
                            var current = Snap(sail);
                            if (!_known.Add(sail)) repair.Observe(current);
                            repair.UpdateAuthority(entry.Values, packet.RepairAck);
                            ShowRepair(sail, current, repair);
                        }
                        else
                        {
                            repair.UpdateAuthority(entry.Values, packet.RepairAck);
                            if (_pending.GetValue(Model) is Dictionary<string, float[]> pending)
                                pending[entry.Key] = entry.Values;
                        }
                        _synced[entry.Key] = (float[])entry.Values.Clone();
                    }
                }
                if (applied?.Count > 0 && SessionGateway.IsHostOrBubbleLeader())
                {
                    var entries = applied.ToArray();
                    SessionGateway.Send(new SailDamageMsg { RepairAck = true, Entries = entries }, DeliveryMethod.ReliableOrdered);
                    SessionGateway.SendMod(new SailDamageMsg { Entries = entries }, ModFeatures.SailDamage, DeliveryMethod.ReliableOrdered);
                }
            }
            catch (Exception e)
            {
                PatchGuard.Fail(Report, e);
            }
        }

        // Damage model access

        private static void Apply(Sail sail, float[] values)
        {
            _applying = true;
            try
            {
                // Mend reinstates the canvas. Zeroing the snapshot alone leaves the torn visual in place.
                if (!Differs(values, Whole, Same)) _mend.Invoke(Model, new object[] { sail });
                else _restore.Invoke(Model, new object[] { sail, (float[])values.Clone() });
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning($"[SailDmgCompat] Could not apply damage to {sail.sailName}: {e.Message}");
            }
            finally
            {
                _applying = false;
            }
        }

        private static void Send(bool replaceAll, List<SailDamageEntry> entries)
        {
            var packet = new SailDamageMsg { ReplaceAll = replaceAll, Entries = entries.ToArray() };
            SessionGateway.SendMod(packet, ModFeatures.SailDamage, DeliveryMethod.ReliableOrdered);
        }

        private static Dictionary<string, Sail> SailsByKey()
        {
            var map = new Dictionary<string, Sail>();
            foreach (var sail in UnityEngine.Object.FindObjectsOfType<Sail>())
            {
                string key = Key(sail);
                if (key != null && !map.ContainsKey(key)) map[key] = sail;
            }
            return map;
        }

        private static string Key(Sail sail)
        {
            try { return _saveKey.Invoke(null, new object[] { sail }) as string; }
            catch { return null; }
        }

        private static float[] Snap(Sail sail)
        {
            var v = _snapshot.Invoke(Model, new object[] { sail }) as float[];
            return v != null && v.Length >= 6 ? v : Whole;
        }

        private static SailRepairQueue RepairFor(string key)
        {
            if (!_repairs.TryGetValue(key, out var repair))
            {
                repair = new SailRepairQueue(Whole);
                if (_synced.TryGetValue(key, out var synced))
                    repair.UpdateAuthority((float[])synced.Clone(), ack: false);
                _repairs.Add(key, repair);
            }
            return repair;
        }

        private static void ShowRepair(Sail sail, float[] current, SailRepairQueue repair)
        {
            var shown = repair.Preview();
            if (Differs(current, shown, Same))
            {
                Apply(sail, shown);
                current = Snap(sail);
            }
            repair.MarkDisplayed(current);
        }

        private static float[] AddDelta(float[] baseline, float[] delta)
        {
            var values = new float[SailDamageEntry.ValueCount];
            for (int i = 0; i < values.Length; i++) values[i] = Mathf.Clamp01(baseline[i] + delta[i]);
            return values;
        }

        private static bool Differs(float[] a, float[] b, float eps)
        {
            for (int i = 0; i < 6; i++)
                if (Mathf.Abs(a[i] - b[i]) > eps) return true;
            return false;
        }

        // Publish full repair and tear-off immediately even when the delta is below the regular threshold.
        private static bool Worth(float[] now, float[] last)
        {
            if (Differs(now, last, SendStep)) return true;
            if (!Differs(now, last, Same)) return false;
            bool nowWhole = !Differs(now, Whole, Same), lastWhole = !Differs(last, Whole, Same);
            if (nowWhole != lastWhole) return true;
            for (int i = 0; i < 6; i += 2)
                if ((now[i] >= 0.999f) != (last[i] >= 0.999f)) return true;
            return false;
        }

    }
}
