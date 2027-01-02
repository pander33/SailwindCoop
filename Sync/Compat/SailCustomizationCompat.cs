using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Linq;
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
        public static bool Ready { get => _adapterReady && ModApi.ModSyncOwnership.AdapterMayRun(Guid); private set => _adapterReady = value; }
        private static bool _adapterReady;

        private static bool Active => Ready && SessionGateway.CanReceiveModState() &&
            SessionGateway.HasRemoteModFeature(ModFeatures.SailCustomization);

        private static Type _stateType;
        private static MethodInfo _of, _set, _encode, _decode, _key;
        private static FieldInfo _current, _committed, _pending;
        private static FieldInfo _colorSource, _baseColor, _repaint, _paintCanvas, _canvasMat, _canvasTwin;
        private static MethodInfo _isEmptyPaint;
        private static bool _receivedBaseline;
        private static readonly Dictionary<string, string> Paint = new Dictionary<string, string>(StringComparer.Ordinal);
        private static readonly Dictionary<string, Sail> Installed = new Dictionary<string, Sail>(StringComparer.Ordinal);
        private static readonly Dictionary<string, string> PreShipyardPaint = new Dictionary<string, string>(StringComparer.Ordinal);
        private static readonly HashSet<string> PreShipyardEditedBoatKeys = new HashSet<string>(StringComparer.Ordinal);
        private static readonly HashSet<string> ApplyPending = new HashSet<string>(StringComparer.Ordinal);
        private static readonly List<string> Applied = new List<string>();
        private static bool _baselined;
        private static bool _inShipyard;
        private static bool _exitPending;       // the visit ended, its outcome is not compared yet
        private static bool _removalsPending;   // sails taken off during the visit are not cleared yet
        private static Transform _editedRoot;
        private static readonly Dictionary<int, float> RemoteRebuildUntil = new Dictionary<int, float>();
        private static float _scanAt;
        private static CoopLog.Repeat _faults;

        // Only a received configuration can temporarily detach another player's sails.
        // Ordinary preview, commit and close notifications also invalidate the hull's controls.
        internal static void OnRemoteHullRebuild(ushort hull)
        {
            if (Ready) RemoteRebuildUntil[hull] = Time.unscaledTime + 2.5f;
        }

        private static bool Rebuilding(string key, float now)
        {
            if (RemoteRebuildUntil.Count == 0) return false;
            // EmblemStore.SaveKey starts with the vessel's scene index and a colon.
            int end = key.IndexOf(':');
            if (end <= 0 || !int.TryParse(key.Substring(0, end), out int hull) ||
                !RemoteRebuildUntil.TryGetValue(hull, out float until)) return false;
            if (now < until) return true;
            RemoteRebuildUntil.Remove(hull);
            return false;
        }

        public static void Init()
        {
            _adapterReady = false;
            _colorSource = _baseColor = _repaint = _paintCanvas = _canvasMat = _canvasTwin = null;
            _isEmptyPaint = null;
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
            // Local color integration is independent of session negotiation. This private
            // presentation contract is qualified against Sail Emblems 1.2.2 only.
            try
            {
                if (info.Metadata.Version == new Version(1, 2, 2) && asm.GetName().Version == new Version(1, 2, 2, 0))
                {
                    _colorSource = AccessTools.Field(emblem, "source");
                    _baseColor = AccessTools.Field(emblem, "sailColor");
                    _repaint = AccessTools.Field(emblem, "repaint");
                    _paintCanvas = AccessTools.Field(emblem, "pc");
                    _canvasMat = AccessTools.Field(_paintCanvas?.FieldType, "Mat");
                    _canvasTwin = AccessTools.Field(_paintCanvas?.FieldType, "Twin");
                    _isEmptyPaint = AccessTools.PropertyGetter(_stateType, "IsEmpty");
                }
            }
            catch (Exception e) { Warn("bind optional furled color contract", e); }
            _adapterReady = true;
            Plugin.Logger.LogInfo("[SailCustomization] Ready for Sail Customization " + info.Metadata.Version);
        }

        // 1.2.2 Recoloured reads ClothSlot.OnCloth and returns on the native placeholder.
        // Refresh/LateUpdate consumes repaint against its own source and writes Worn (the
        // stored unfurled material while furled). Never tint the vendor's baked canvas,
        // take ownership of its material, or create an emblem just to change a color.
        internal static bool TryRecolorFurledEmblem(Sail sail, ReefEffectAnimUniversal reef, Material worn, Color color, out Material nextWorn)
        {
            nextWorn = worn;
            bool ownsWorn = false;
            if (_of == null || _current == null || _paintCanvas == null ||
                _colorSource?.FieldType != typeof(Material) || _baseColor?.FieldType != typeof(Color) ||
                _repaint?.FieldType != typeof(bool) || _canvasMat?.FieldType != typeof(Material) ||
                _canvasTwin?.FieldType != typeof(Material) || _isEmptyPaint == null ||
                sail == null || worn == null || worn == Refs.emptyMaterial) return false;
            try
            {
                var emblem = _of.Invoke(null, new object[] { sail, false }) as UnityEngine.Object;
                if (emblem == null || (bool)_isEmptyPaint.Invoke(_current.GetValue(emblem), null)) return false;
                var canvas = _paintCanvas.GetValue(emblem);
                var mat = canvas != null ? _canvasMat.GetValue(canvas) as Material : null;
                var twin = canvas != null ? _canvasTwin.GetValue(canvas) as Material : null;
                var source = _colorSource.GetValue(emblem) as Material;
                if (source == null || source == Refs.emptyMaterial || source == mat || source == twin) return false;
                bool verifiedPair = mat == null && twin == null &&
                    SailColorLifecyclePatches.IsVerifiedFurledSourcePair(sail, reef, source, worn);
                // Verify the exact representation of this sail, not ownership of
                // the base material: Refresh can copy a shared renderer reference into source.
                var match = SailColorSourceOwnership.ClassifyFurledEmblemWorn(
                    source, worn, mat, twin, Refs.emptyMaterial,
                    worn.mainTexture, mat != null ? mat.mainTexture : null, twin != null ? twin.mainTexture : null,
                    verifiedPair);
                ownsWorn = match != FurledEmblemMatch.None;
                if (!ownsWorn) return false;
                if (match == FurledEmblemMatch.VerifiedFurledPair)
                {
                    var writable = SailColorLifecyclePatches.ResolvePrivateEmblemSource(
                        sail, source, worn, verifiedFurledPair: true, out var projectedWorn);
                    if (writable != source) _colorSource.SetValue(emblem, writable);
                    SailColorLifecyclePatches.InvalidateFurledSourcePair(sail, reef);
                    nextWorn = projectedWorn;
                    if (writable.HasProperty("_Color")) writable.color = color;
                }
                else if (source.HasProperty("_Color"))
                {
                    var writable = SailColorLifecyclePatches.ResolvePrivateEmblemSource(
                        sail, source, worn, verifiedFurledPair: false, out var projectedWorn);
                    // The vendor retains this private base for TakeOff and later paint jobs.
                    // Never destroy or modify its prior foreign source. Reuse an already
                    // owned base on subsequent recolors; cleaning up the sail releases it.
                    if (writable != source) _colorSource.SetValue(emblem, writable);
                    nextWorn = projectedWorn;
                    writable.color = color;
                }
                _baseColor.SetValue(emblem, color);
                _repaint.SetValue(emblem, true);
                return true;
            }
            // An optional repaint fault must not fall through to tinting an already
            // identified baked canvas. Keep the vendor representation intact.
            catch (Exception e) { Warn("repaint furled sail", e); return ownsWorn; }
        }
        public static void Tick()
        {
            if (!Active || CoopBehaviour.Instance?.PlayingCoop != true) return;
            var yard = GameState.currentShipyard;
            var ship = yard != null ? yard.GetCurrentBoat() : null;
            var root = ship != null ? ship.transform : null;
            // Do not miss quick visits between periodic scans, or compare on the frame of discharge.
            if (!_exitPending && Time.unscaledTime < _scanAt && _inShipyard == (root != null) &&
                (!_inShipyard || root == _editedRoot)) return;
            if (SessionGateway.IsDedicatedActive && CoopBehaviour.Instance?.Dedicated?.HasPublishedWorldSession != true) return;
            if (!_baselined)
            {
                if (!SessionGateway.IsDedicatedPlaying) return;
                // A received end marker (even with zero rows) always wins. Only an owner opening
                // a fresh world without any sidecar can seed its existing paint.
                if (_receivedBaseline || CoopBehaviour.Instance?.IsInOwnHostedBubbleWorld != true)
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
                    catch (Exception e) { Warn("apply dedicated paint baseline", e); return; }
                }
                _baselined = true;
            }
            _scanAt = Time.unscaledTime + 0.5f;
            try
            {
                bool inShipyard = root != null;
                if (_inShipyard && root != _editedRoot)
                {
                    // Leaving the yard may rebuild every sail in this frame, and the destroyed ones are
                    // still found until it ends. Compare on the next tick.
                    _inShipyard = false;
                    _exitPending = true;
                    return;
                }
                var previous = new Dictionary<string, Sail>(Installed, StringComparer.Ordinal);
                Scan();
                float now = Time.unscaledTime;
                if (inShipyard)
                {
                    if (!_inShipyard)
                    {
                        _inShipyard = true;
                        Transform editedRoot = root;
                        // Coming straight back with the same hull continues the visit.
                        bool sameHull = editedRoot == _editedRoot;
                        if (!sameHull || !(_exitPending || _removalsPending))
                            PreShipyardEditedBoatKeys.Clear();
                        if (!sameHull || !_exitPending)
                        {
                            PreShipyardPaint.Clear();
                            foreach (var pair in Installed)
                                PreShipyardPaint[pair.Key] = ReadCommitted(pair.Value);
                        }
                        _exitPending = false;
                        _removalsPending = false;
                        _editedRoot = editedRoot;
                        // A removal can precede this first scan. Include already observed keys
                        // for this vessel, even if Unity has destroyed the old Sail component.
                        var saveable = editedRoot.GetComponent<SaveableObject>();
                        if (saveable != null)
                        {
                            string prefix = saveable.sceneIndex + ":";
                            foreach (string key in previous.Keys)
                                if (key.StartsWith(prefix, StringComparison.Ordinal))
                                    PreShipyardEditedBoatKeys.Add(key);
                        }
                    }
                    // Collected on every tick: a sail can be bought, painted and removed in one visit.
                    if (_editedRoot != null)
                        foreach (var pair in Installed)
                            if (pair.Value != null && pair.Value.transform.IsChildOf(_editedRoot))
                                PreShipyardEditedBoatKeys.Add(pair.Key);
                }
                else if (_exitPending)
                {
                    _exitPending = false;
                    _removalsPending = true;
                    // If the local player committed new paint while in the shipyard, drop any
                    // older deferred remote paint for those sails so local commits are not undone.
                    foreach (var pair in Installed)
                    {
                        if (!ApplyPending.Contains(pair.Key) || !PreShipyardEditedBoatKeys.Contains(pair.Key)) continue;
                        string actual = ReadCommitted(pair.Value);
                        PreShipyardPaint.TryGetValue(pair.Key, out string before);
                        if (actual != (before ?? "") && !(actual.Length == 0 && Rebuilding(pair.Key, now)))
                            ApplyPending.Remove(pair.Key);
                    }
                    foreach (var key in PreShipyardPaint.Keys)
                        if (!Installed.ContainsKey(key) && !ApplyPending.Contains(key) &&
                            !PreShipyardEditedBoatKeys.Contains(key) && !Rebuilding(key, now))
                            Paint.Remove(key);
                    PreShipyardPaint.Clear();
                }

                if (_removalsPending && !inShipyard)
                    ClearRemovedSails(Installed, now);

                // Prune uninstalled sails so a new plain sail placed at the same slot later does
                // not inherit a deleted sail's old paint, unless a remote refit is rebuilding the hull.
                if (!inShipyard)
                {
                    foreach (var key in previous.Keys)
                        if (!Installed.ContainsKey(key) && !ApplyPending.Contains(key) &&
                            !(_removalsPending && PreShipyardEditedBoatKeys.Contains(key)) && !Rebuilding(key, now))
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
                    if (actual.Length == 0 && known.Length > 0 && Rebuilding(pair.Key, now) &&
                        (!previous.TryGetValue(pair.Key, out var old) || old != pair.Value))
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

        // A disconnect can fall between discharge and the next two Tick calls. Never commit
        // a preview, or infer removals from the disappearing objects of an unloading scene.
        internal static void FlushRemovedSails()
        {
            if (!_inShipyard && !_exitPending && !_removalsPending) return;
            try { FlushClosedVisit(); }
            catch (Exception e) { Warn("flush removed sails", e); }
        }

        private static void FlushClosedVisit()
        {
            if (!Active || !SessionGateway.IsGameplayConnected() || !GameState.playing ||
                GameState.currentlyLoading || _editedRoot == null || !_editedRoot.gameObject.activeInHierarchy)
                return;
            var yard = GameState.currentShipyard;
            if (yard != null && yard.GetCurrentBoat() != null) return;
            // A failed save can leave the session running. Preserve Tick's previous
            // snapshot and visit state so it can still finish comparing the two layouts.
            var current = new Dictionary<string, Sail>(StringComparer.Ordinal);
            Scan(current);
            ClearRemovedSails(current, Time.unscaledTime, leaving: true);
        }

        // Tells the server which sails of the edited hull are gone, so their paint cannot come back
        // on a new sail in the same place.
        private static void ClearRemovedSails(Dictionary<string, Sail> installed, float now, bool leaving = false)
        {
            // An inactive hull has no sails to find; that is not a removal.
            if (_editedRoot != null && !_editedRoot.gameObject.activeInHierarchy) return;
            if (_editedRoot != null)
            {
                var pending = _pending.GetValue(null) as IDictionary;
                foreach (var key in PreShipyardEditedBoatKeys)
                {
                    if (installed.ContainsKey(key)) continue;
                    if (Rebuilding(key, now)) return;
                    // An incoming paint during a simultaneous refit may belong to a sail
                    // that is still being rebuilt. Its sender owns that change.
                    if (ApplyPending.Contains(key)) continue;
                    if (Paint.TryGetValue(key, out string known) && SharedPaint(known).Length > 0)
                        Send(key, "");
                    Paint.Remove(key);
                    ApplyPending.Remove(key);
                    pending?.Remove(key);
                }
            }
            if (leaving) return;
            PreShipyardEditedBoatKeys.Clear();
            _removalsPending = false;
            _editedRoot = null;
        }

        public static void Receive(SailPaintMsg message, NetPeer peer)
        {
            if (!Active) return;
            try
            {
                if (message.BaselineEnd)
                {
                    // Catch-up may precede the native scene and its EmblemStore.LoadModData.
                    // Scan only when the world has been published, including for an empty list.
                    _receivedBaseline = true;
                    _baselined = false;
                    _scanAt = 0f;
                    return;
                }
                if (message.Key.Length == 0 || SharedPaint(message.Paint) != message.Paint || !TryDecode(message.Paint, out _)) return;
                Paint[message.Key] = message.Paint;
                ApplyPending.Add(message.Key);
            }
            catch (Exception e) { Warn("receive committed paint", e); }
        }

        // Both vendor save-key formats start with the vessel scene index. Match the entire first
        // numeric component, never the mast, sail prefab or counter of a different hull.
        internal static bool IsVesselSailKey(string key, ushort boat)
        {
            if (string.IsNullOrEmpty(key) || boat == 0) return false;
            int end = key.IndexOfAny(new[] { ':', '/' });
            return end > 0 && ushort.TryParse(key.Substring(0, end), out ushort slot) && slot == boat;
        }

        internal static void OnVesselSold(ushort boat)
        {
            if (!Ready) return;
            try
            {
                bool Match(string key) => IsVesselSailKey(key, boat);
                foreach (string key in Paint.Keys.Where(Match).ToArray()) Paint.Remove(key);
                foreach (string key in Installed.Keys.Where(Match).ToArray()) Installed.Remove(key);
                foreach (string key in PreShipyardPaint.Keys.Where(Match).ToArray()) PreShipyardPaint.Remove(key);
                PreShipyardEditedBoatKeys.RemoveWhere(Match);
                ApplyPending.RemoveWhere(Match);
                RemoteRebuildUntil.Remove(boat);
                if (_pending.GetValue(null) is IDictionary pending)
                    foreach (string key in pending.Keys.OfType<string>().Where(Match).ToArray()) pending.Remove(key);
            }
            catch (Exception e) { Warn("retire sold sail paint", e); }
        }
        public static void Reset()
        {
            Paint.Clear();
            Installed.Clear();
            PreShipyardPaint.Clear();
            PreShipyardEditedBoatKeys.Clear();
            ApplyPending.Clear();
            Applied.Clear();
            _baselined = false;
            _receivedBaseline = false;
            _inShipyard = false;
            _exitPending = false;
            _removalsPending = false;
            _editedRoot = null;
            RemoteRebuildUntil.Clear();
            _scanAt = 0f;
        }

        private static void Scan() => Scan(Installed);

        private static void Scan(Dictionary<string, Sail> installed)
        {
            installed.Clear();
            foreach (var sail in UnityEngine.Object.FindObjectsOfType<Sail>())
                // DetachSailFromMast removes the entry immediately, but Unity destroys the
                // object at frame end. SaveKey alone would still give it a plausible key.
                if (sail != null && sail.IsInstalled() &&
                    sail.transform.parent?.GetComponent<Mast>()?.sails?.Contains(sail.gameObject) == true &&
                    _key.Invoke(null, new object[] { sail }) is string key &&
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

        private static void Send(string key, string paint)
        {
            var msg = new SailPaintMsg { Key = key, Paint = paint };
            PaintDelivery.Send(msg, ModFeatures.SailCustomization);
        }

        private static void Warn(string step, Exception e)
            => Plugin.Logger.ReportError("[SailCustomization] Could not " + step, e.InnerException ?? e, ref _faults);
    }
}
