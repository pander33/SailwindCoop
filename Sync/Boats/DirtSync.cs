using System;
using System.Collections.Generic;
using System.Linq;
using LiteNetLib;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>Host-owned, saved dirt textures. Input requests and quiet texture updates are separate.</summary>
    public sealed class DirtSync
    {
        public static DirtSync Instance { get; private set; }
        private static readonly System.Reflection.FieldInfo ExtraCleanables = typeof(SaveableObject).GetField("extraCleanables");
        private static readonly HarmonyLib.AccessTools.FieldRef<SaveableObject, CleanableObject[]> ExtraCleanablesRef =
            InitDirtFieldRef<SaveableObject, CleanableObject[]>("extraCleanables");
        private static readonly HarmonyLib.AccessTools.FieldRef<CleanableObject, SaveableObject> CleanableSaveableRef =
            InitDirtFieldRef<CleanableObject, SaveableObject>("saveable");
        private static readonly HarmonyLib.AccessTools.FieldRef<CleanableObject, Material> CleanableDirtMaterialRef =
            InitDirtFieldRef<CleanableObject, Material>("dirtMaterial");
        private static readonly CleanableObject[] EmptyCleanables = Array.Empty<CleanableObject>();
        private static readonly SaveableObject[] EmptySaveables = Array.Empty<SaveableObject>();

        private static HarmonyLib.AccessTools.FieldRef<T, TField> InitDirtFieldRef<T, TField>(string name)
        {
            try { return HarmonyLib.AccessTools.FieldRefAccess<T, TField>(name); }
            catch { return null; }
        }

        private static SaveableObject ReadSaveable(CleanableObject target)
            => CleanableSaveableRef != null ? CleanableSaveableRef(target) : ItemComponents.Read<SaveableObject>(target, "saveable");

        private static Material ReadDirtMaterial(CleanableObject target)
            => CleanableDirtMaterialRef != null ? CleanableDirtMaterialRef(target) : ItemComponents.Read<Material>(target, "dirtMaterial");
        private readonly CoopNet _net;
        private readonly Func<bool> _guestWorldLoaded;
        private sealed class Result { internal DirtOutcome Outcome = DirtOutcome.Fault; }
        private sealed class Surface
        {
            internal int Id;
            internal int Index;
            internal long Key => SurfaceKey(Id, Index);
            internal CleanableObject Target;
            internal byte[] Png;
            internal uint Revision = 1;
            internal bool Dirty;
            internal bool NeedsCapture;
            internal float LastSent = float.NegativeInfinity;
            // Latest request per actor still owed an acknowledgement in the next coalesced texture.
            internal readonly Dictionary<uint, KeyValuePair<uint, DirtOutcome>> Acks = new Dictionary<uint, KeyValuePair<uint, DirtOutcome>>();
            internal readonly ItemStateGate Gate = new ItemStateGate();
            internal readonly OperationLedger<Result> Operations = new OperationLedger<Result>();
        }
        private sealed class Incoming
        {
            internal readonly ChunkAccumulator<byte> Chunks = new ChunkAccumulator<byte>();
            internal DirtStateMsg Header;
            internal string Key;
            internal byte[] Ready;
        }
        private readonly Dictionary<long, Surface> _surfaces = new Dictionary<long, Surface>();
        private readonly Dictionary<CleanableObject, Surface> _byTarget = new Dictionary<CleanableObject, Surface>();
        private readonly Dictionary<long, Incoming> _incoming = new Dictionary<long, Incoming>();
        private readonly HashSet<long> _pendingRefitCleans = new HashSet<long>();
        private uint _nextRequest;
        private float _scanTimer;
        public string LastAction { get; private set; } = "—";
        public DirtSync(CoopNet net, Func<bool> guestWorldLoaded)
        { _net = net; _guestWorldLoaded = guestWorldLoaded; Instance = this; }
        internal bool Connected => SessionGateway.IsConnected(_net);
        private bool WorldReady => Connected && GameState.playing && !GameState.currentlyLoading &&
            (SessionGateway.IsP2PHost(_net) || SessionGateway.IsDedicatedPlaying || _guestWorldLoaded());
        internal bool IsClient => SessionGateway.IsBubbleMember(_net) && WorldReady;
        private static long SurfaceKey(int sceneIndex, int surfaceIndex) => ((long)sceneIndex << 32) | (uint)surfaceIndex;
        internal static CleanableObject[] ExtraSurfaces(SaveableObject saveable)
        {
            if (saveable == null) return EmptyCleanables;
            if (ExtraCleanablesRef != null) return ExtraCleanablesRef(saveable) ?? EmptyCleanables;
            return ExtraCleanables?.GetValue(saveable) as CleanableObject[] ?? EmptyCleanables;
        }
        private static CleanableObject Find(int sceneIndex, int surfaceIndex)
        {
            var slm = SaveLoadManager.instance;
            var objects = slm != null ? slm.GetCurrentObjects() : null;
            if (objects == null || sceneIndex < 0 || sceneIndex >= objects.Length || objects[sceneIndex] == null) return null;
            var owner = objects[sceneIndex];
            if (surfaceIndex == -1) return owner.GetCleanable();
            var extra = ExtraSurfaces(owner);
            return surfaceIndex >= 0 && surfaceIndex < extra.Length ? extra[surfaceIndex] : null;
        }
        private static bool Address(CleanableObject target, out int id, out int index)
        {
            id = 0; index = -1;
            if (target == null) return false;
            var saveable = ReadSaveable(target);
            if (saveable == null) return false;
            id = saveable.sceneIndex;
            if (saveable.GetCleanable() != target)
            {
                index = Array.IndexOf(ExtraSurfaces(saveable), target);
                if (index < 0) return false;
            }
            return Find(id, index) == target;
        }
        internal static bool Registered(CleanableObject target) => Address(target, out _, out _);
        private Surface Bind(CleanableObject target)
        {
            if (target == null) return null;
            if (_byTarget.TryGetValue(target, out var cached) && cached.Target == target) return cached;
            if (!Address(target, out int id, out int index) || ReadDirtMaterial(target) == null ||
                !DirtPainter.HasTexture(target)) return null;
            long key = SurfaceKey(id, index);
            if (_surfaces.TryGetValue(key, out var old))
            {
                if (old.Target != target)
                {
                    if (!ReferenceEquals(old.Target, null)) _byTarget.Remove(old.Target);
                    old.Target = target;
                    _byTarget[target] = old;
                    if (SessionGateway.IsBubbleLeader(_net)) { Capture(old); old.Dirty = true; }
                    else { old.Png = null; RequestBaseline(old); }
                }
                return old;
            }
            bool isLeader = SessionGateway.IsBubbleLeader(_net);
            var surface = new Surface
            {
                Id = id, Index = index, Target = target,
                Png = isLeader ? DirtPainter.Capture(target) : null,
                Dirty = isLeader
            };
            _surfaces[key] = surface;
            _byTarget[target] = surface;
            if (SessionGateway.IsBubbleMember(_net)) RequestBaseline(surface);
            return surface;
        }
        private void RequestBaseline(Surface surface) => SessionGateway.Send(_net, new DirtRequestMsg
        {
            SceneIndex = surface.Id, SurfaceIndex = surface.Index, Action = DirtAction.Baseline
        }, DeliveryMethod.ReliableOrdered);
        internal bool BeforeStroke(CleanableObject target)
        {
            if (!WorldReady || !InteractionContext.HasInput || InteractionContext.Suppressed) return false;
            var surface = Bind(target);
            if (surface == null) return false;
            FinishPendingRefitClean(surface);
            return true;
        }
        internal void AfterStroke(CleanableObject target, Vector2 uv, bool colorPass)
        {
            if (InteractionContext.Suppressed || !WorldReady) return;
            var surface = Bind(target); if (surface == null) return;
            Submit(surface, DirtAction.Stroke, uv.x, uv.y, colorPass);
            LastAction = "out clean scene=" + surface.Id;
        }
        internal bool CleanFully(CleanableObject target)
        {
            if (!WorldReady || !Address(target, out int scene, out int index)) return false;
            if (ShipyardRefitPatches.RecordCleaning(scene, index))
            {
                if (SessionGateway.IsBubbleLeader(_net)) ApplyRefitClean(scene, index);
                return true;
            }
            var surface = Bind(target); if (surface == null) return false;
            if (SessionGateway.IsBubbleMember(_net) && !InteractionContext.HasInput) return true;
            byte[] before = DirtPainter.Capture(target);
            DirtPainter.Clean(target);
            if (InteractionContext.HasInput && !InteractionContext.Suppressed && !before.SequenceEqual(DirtPainter.Capture(target)))
            {
                Submit(surface, DirtAction.CleanFully, 0, 0, false);
                LastAction = "out clean fully scene=" + surface.Id;
            }
            else if (SessionGateway.IsBubbleLeader(_net)) Capture(surface);
            return true;
        }
        private void Submit(Surface surface, DirtAction action, float u, float v, bool colorPass)
        {
            if (SessionGateway.IsBubbleLeader(_net)) { surface.NeedsCapture = true; surface.Dirty = true; return; } // Tick captures & sends the coalesced texture.
            if (!SessionGateway.IsBubbleMember(_net)) return;
            surface.Png = null;
            if (++_nextRequest == 0) ++_nextRequest; surface.Gate.Begin(_nextRequest);
            SessionGateway.Send(_net, new DirtRequestMsg { SceneIndex = surface.Id, SurfaceIndex = surface.Index, Action = action, U = u, V = v,
                ColorPass = colorPass, RequestId = _nextRequest }, DeliveryMethod.ReliableOrdered);
        }
        internal void TextureChanged(CleanableObject target)
        {
            if (!Connected) return;
            if (SessionGateway.IsBubbleMember(_net))
            {
                if (!InteractionContext.Suppressed && target != null && _byTarget.TryGetValue(target, out var clientSurface))
                    clientSurface.Png = null;
                return;
            }
            if (!SessionGateway.IsBubbleLeader(_net)) return;
            var surface = Bind(target);
            if (surface == null) return;
            surface.NeedsCapture = true;
            surface.Dirty = true;
        }
        private static bool Capture(Surface surface)
        {
            if (surface == null || !DirtPainter.HasTexture(surface.Target)) return false;
            surface.NeedsCapture = false;
            byte[] png = DirtPainter.Capture(surface.Target);
            if (surface.Png != null && surface.Png.SequenceEqual(png)) return false;
            surface.Png = png; surface.Revision++; surface.Dirty = true; return true;
        }
        public void Tick(float dt)
        {
            if (!WorldReady) return;
            float scanInterval = (_pendingRefitCleans.Count != 0 || _surfaces.Count == 0) ? 0.5f : 2.0f;
            _scanTimer += dt;
            if (_scanTimer >= scanInterval)
            {
                _scanTimer = 0;
                if (_pendingRefitCleans.Count != 0) _pendingRefitCleans.RemoveWhere(RetryRefitClean);
                SaveLoadManager slm = SaveLoadManager.instance;
                var currentObjects = (slm != null ? slm.GetCurrentObjects() : null) ?? EmptySaveables;
                for (int oi = 0; oi < currentObjects.Length; oi++)
                {
                    var obj = currentObjects[oi];
                    if (obj == null) continue;
                    Bind(obj.GetCleanable());
                    var extra = ExtraSurfaces(obj);
                    for (int ei = 0; ei < extra.Length; ei++) Bind(extra[ei]);
                }
            }
            bool isLeader = SessionGateway.IsBubbleLeader(_net);
            bool isMember = SessionGateway.IsBubbleMember(_net);
            foreach (var surface in _surfaces.Values)
            {
                if (surface.Target == null) continue;
                if (isLeader && surface.Dirty && Time.unscaledTime - surface.LastSent >= SendInterval) Flush(surface);
                if (isMember && _incoming.TryGetValue(surface.Key, out var incoming) && incoming.Ready != null &&
                    Apply(surface, incoming.Header, incoming.Ready)) _incoming.Remove(surface.Key);
            }
        }
        private const float SendInterval = 0.25f;
        private void Flush(Surface surface)
        {
            if (surface.NeedsCapture)
            {
                bool changed;
                try { changed = Capture(surface); }
                catch (Exception error)
                {
                    surface.NeedsCapture = false;
                    surface.Dirty = false;
                    surface.LastSent = Time.unscaledTime;
                    if (surface.Acks.Count > 0)
                    {
                        foreach (var ack in new List<KeyValuePair<uint, KeyValuePair<uint, DirtOutcome>>>(surface.Acks))
                            SessionGateway.Send(_net, new DirtStateMsg { SceneIndex = surface.Id, SurfaceIndex = surface.Index,
                                Requester = ack.Key, RequestId = ack.Value.Key, Outcome = DirtOutcome.Fault }, DeliveryMethod.ReliableOrdered);
                        surface.Acks.Clear();
                    }
                    Plugin.Logger.LogWarning("[DirtSync] host scene=" + surface.Id + " flush capture fault: " + error);
                    return;
                }
                if (!changed && surface.Acks.Count == 0)
                {
                    surface.Dirty = false;
                    surface.LastSent = Time.unscaledTime;
                    return;
                }
            }
            if (surface.Acks.Count == 0) { Send(surface, null); return; }
            foreach (var ack in new List<KeyValuePair<uint, KeyValuePair<uint, DirtOutcome>>>(surface.Acks))
                Send(surface, null, ack.Key, ack.Value.Key, ack.Value.Value);
            surface.Acks.Clear();
        }
        public void OnRequest(DirtRequestMsg msg, NetPeer peer)
        {
            if (!SessionGateway.IsBubbleLeader(_net)) return;
            uint actor = SessionGateway.SenderNetId(_net, peer); if (actor == 0) return;
            var surface = Bind(Find(msg.SceneIndex, msg.SurfaceIndex));
            if (surface == null)
            { SessionGateway.Send(_net, peer, new DirtStateMsg { SceneIndex = msg.SceneIndex, SurfaceIndex = msg.SurfaceIndex, Requester = actor, RequestId = msg.RequestId,
                Outcome = DirtOutcome.MissingObject }, DeliveryMethod.ReliableOrdered); return; }
            FinishPendingRefitClean(surface);
            if (msg.Action == DirtAction.Baseline) { Capture(surface); Send(surface, peer); return; }
            var result = new Result();
            if (!surface.Operations.TryBegin(actor, msg.RequestId, result, out var previous))
            { if (surface.NeedsCapture) Capture(surface); Send(surface, peer, actor, msg.RequestId, previous.Outcome); return; }
            try
            {
                using (InteractionContext.Begin(InteractionSource.RemoteApply))
                {
                    if (msg.Action == DirtAction.Stroke) DirtPainter.Stroke(surface.Target, msg.U, msg.V, msg.ColorPass);
                    else if (msg.Action == DirtAction.CleanFully) DirtPainter.Clean(surface.Target);
                }
                result.Outcome = DirtOutcome.Applied;
            }
            catch (Exception error) { Plugin.Logger.LogWarning("[DirtSync] host scene=" + surface.Id + " request=" + msg.RequestId + " effect fault: " + error); }
            finally
            {
                // Even a partially applied Unity operation is acknowledged with its actual current texture.
                // Defer PNG encoding to Tick/Flush (4 Hz) so per-frame scrubbing never stalls the main thread.
                surface.NeedsCapture = true;
                LastAction = "in clean scene=" + surface.Id + " actor=" + actor;
                surface.Acks[actor] = new KeyValuePair<uint, DirtOutcome>(msg.RequestId, result.Outcome);
                surface.Dirty = true;
            }
        }
        private void Send(Surface surface, NetPeer peer, uint actor = 0, uint request = 0, DirtOutcome outcome = DirtOutcome.Applied)
        {
            int total = surface.Png.Length;
            int chunks = Math.Max(1, (total + 4095) / 4096);
            if (chunks > DirtStateMsg.MaxChunks) throw new System.IO.InvalidDataException("dirt texture exceeds chunk format");
            for (int i = 0; i < chunks; i++)
            {
                int offset = i * 4096;
                int len = Math.Max(0, Math.Min(4096, total - offset));
                byte[] slice = len == 0 ? Array.Empty<byte>() : new byte[len];
                if (len > 0) Buffer.BlockCopy(surface.Png, offset, slice, 0, len);
                var msg = new DirtStateMsg { SceneIndex = surface.Id, SurfaceIndex = surface.Index, Revision = surface.Revision, Requester = actor, RequestId = request,
                    Outcome = outcome, Chunk = (ushort)i, Chunks = (ushort)chunks, Png = slice };
                if (peer == null) SessionGateway.Send(_net, msg, DeliveryMethod.ReliableOrdered); else SessionGateway.Send(_net, peer, msg, DeliveryMethod.ReliableOrdered);
            }
            if (peer == null) { surface.Dirty = false; surface.LastSent = Time.unscaledTime; }
        }
        public void OnState(DirtStateMsg msg, NetPeer peer)
        {
            if (!SessionGateway.IsBubbleMember(_net) || !SessionGateway.IsFromServerOrHost(_net, peer)) return;
            long address = SurfaceKey(msg.SceneIndex, msg.SurfaceIndex);
            _surfaces.TryGetValue(address, out var surface);
            if (msg.Outcome == DirtOutcome.MissingObject || (msg.Outcome == DirtOutcome.Fault && msg.Png.Length == 0))
            {
                surface?.Gate.Cancel(msg.Requester, msg.RequestId, SessionGateway.LocalNetId(_net));
                // A failed lookup or request does not supersede a complete authoritative texture.
                Plugin.Logger.LogWarning("[DirtSync] host outcome=" + msg.Outcome + " scene=" + msg.SceneIndex + " request=" + msg.RequestId); return;
            }
            if (surface != null && !Eligible(surface, msg)) return;
            if (!_incoming.TryGetValue(address, out var incoming)) _incoming[address] = incoming = new Incoming();
            if (incoming.Header != null && unchecked((int)(msg.Revision - incoming.Header.Revision)) < 0) return;
            string key = msg.Revision + ":" + msg.Requester + ":" + msg.RequestId + ":" + (byte)msg.Outcome;
            if (incoming.Key != key) { incoming.Key = key; incoming.Ready = null; }
            incoming.Header = msg;
            byte[] complete = incoming.Chunks.Add(key, msg.Chunk, msg.Chunks, msg.Png);
            if (complete == null) return;
            incoming.Ready = complete;
            if (WorldReady && surface != null && Apply(surface, msg, complete)) _incoming.Remove(address);
        }
        private bool Eligible(Surface surface, DirtStateMsg msg) => unchecked((int)(msg.Revision - surface.Gate.Version)) >= 0 &&
            (!surface.Gate.Pending || (msg.Requester == SessionGateway.LocalNetId(_net) && msg.RequestId == surface.Gate.PendingRequest));
        private static bool ByteArraysEqual(byte[] a, byte[] b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a == null || b == null || a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
            return true;
        }

        private bool Apply(Surface surface, DirtStateMsg msg, byte[] png)
        {
            if (!Eligible(surface, msg)) return true; // Finished obsolete transfer cannot replace prediction.
            if (surface.Target == null || ReadDirtMaterial(surface.Target) == null ||
                !DirtPainter.HasTexture(surface.Target)) return false;
            if (!ByteArraysEqual(surface.Png, png))
            {
                var texture = DirtPainter.Decode(png);
                try { using (InteractionContext.Begin(InteractionSource.RemoteApply)) surface.Target.ApplyNewDirtTexture(texture); texture = null; }
                finally { if (texture != null) UnityEngine.Object.Destroy(texture); }
            }
            surface.Gate.Receive(msg.Revision, msg.Revision, msg.Requester, msg.RequestId, SessionGateway.LocalNetId(_net), out var semantic, out var pose);
            surface.Revision = msg.Revision; surface.Png = png; // No interaction diagnostics for state/echo/baseline.
            return true;
        }
        public void Clear()
        { _surfaces.Clear(); _byTarget.Clear(); _incoming.Clear(); _pendingRefitCleans.Clear(); _nextRequest = 0; _scanTimer = 0; LastAction = "—"; }

        internal void ApplyRefitClean(int scene, int index)
        {
            if (!SessionGateway.IsBubbleLeader(_net)) return;
            // An option enabled by this very order can still be waiting for CleanableObject.Start.
            long address = SurfaceKey(scene, index);
            _pendingRefitCleans.Add(address);
            if (RetryRefitClean(address)) _pendingRefitCleans.Remove(address);
        }
        private bool TryApplyRefitClean(long address)
        {
            var surface = Bind(Find((int)(address >> 32), unchecked((int)address)));
            if (surface == null) return false;
            ApplyRefitClean(surface);
            return true;
        }
        private bool RetryRefitClean(long address)
        {
            try { return TryApplyRefitClean(address); }
            catch (Exception error) { ShipyardSync.Report("deferred refit clean", error); return false; }
        }
        private void FinishPendingRefitClean(Surface surface)
        {
            if (!_pendingRefitCleans.Contains(surface.Key)) return;
            ApplyRefitClean(surface);
            _pendingRefitCleans.Remove(surface.Key);
        }
        private static void ApplyRefitClean(Surface surface)
        {
            using (InteractionContext.Begin(InteractionSource.RemoteApply)) DirtPainter.Clean(surface.Target);
            Capture(surface);
            surface.Dirty = true;
        }
    }
}
