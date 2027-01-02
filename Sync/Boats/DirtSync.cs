using System;
using System.Collections.Generic;
using System.Linq;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>The bubble simulator paints addressed surfaces; WorldServer routes requests and quiet texture updates.</summary>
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
            internal bool NeedsCapture, NeedsBaseline;
            internal float NextBaselineRetry;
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
            internal int Count, Next, PartSize;
            internal byte[] Ready;
        }
        private readonly Dictionary<long, Surface> _surfaces = new Dictionary<long, Surface>();
        private readonly Dictionary<CleanableObject, Surface> _byTarget = new Dictionary<CleanableObject, Surface>();
        private readonly Dictionary<long, Incoming> _incoming = new Dictionary<long, Incoming>();
        private readonly HashSet<long> _pendingRefitCleans = new HashSet<long>();
        private uint _nextRequest;
        private float _scanTimer;
        private DedicatedClientSession _textureClient;
        private long _textureTicket;
        private uint _textureBubble, _textureEpoch, _textureLeader, _textureLocal;
        public string LastAction { get; private set; } = "—";
        public DirtSync() { Instance = this; }
        internal bool Connected => SessionGateway.IsConnected();
        private bool WorldReady => Connected && GameState.playing && !GameState.currentlyLoading;
        internal bool IsClient => SessionGateway.IsBubbleMember() && WorldReady;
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
                    if (SessionGateway.IsBubbleLeader()) { Capture(old); old.Dirty = true; }
                    else { old.Png = null; RequestBaseline(old); }
                }
                return old;
            }
            bool isLeader = SessionGateway.IsBubbleLeader();
            var surface = new Surface
            {
                Id = id, Index = index, Target = target,
                Png = isLeader ? DirtPainter.Capture(target) : null,
                Dirty = isLeader
            };
            _surfaces[key] = surface;
            _byTarget[target] = surface;
            if (SessionGateway.IsBubbleMember()) RequestBaseline(surface);
            return surface;
        }
        private void RequestBaseline(Surface surface) => SessionGateway.Send(new DirtRequestMsg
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
                if (SessionGateway.IsBubbleLeader()) ApplyRefitClean(scene, index);
                return true;
            }
            var surface = Bind(target); if (surface == null) return false;
            if (SessionGateway.IsBubbleMember() && !InteractionContext.HasInput) return true;
            byte[] before = DirtPainter.Capture(target);
            DirtPainter.Clean(target);
            if (InteractionContext.HasInput && !InteractionContext.Suppressed && !before.SequenceEqual(DirtPainter.Capture(target)))
            {
                Submit(surface, DirtAction.CleanFully, 0, 0, false);
                LastAction = "out clean fully scene=" + surface.Id;
            }
            else if (SessionGateway.IsBubbleLeader()) Capture(surface);
            return true;
        }
        private void Submit(Surface surface, DirtAction action, float u, float v, bool colorPass)
        {
            if (SessionGateway.IsBubbleLeader()) { surface.NeedsCapture = true; surface.Dirty = true; return; } // Tick captures & sends the coalesced texture.
            if (!SessionGateway.IsBubbleMember()) return;
            surface.Png = null;
            if (++_nextRequest == 0) ++_nextRequest; surface.Gate.Begin(_nextRequest);
            SessionGateway.Send(new DirtRequestMsg { SceneIndex = surface.Id, SurfaceIndex = surface.Index, Action = action, U = u, V = v,
                ColorPass = colorPass, RequestId = _nextRequest }, DeliveryMethod.ReliableOrdered);
        }
        internal void TextureChanged(CleanableObject target)
        {
            if (!Connected) return;
            if (SessionGateway.IsBubbleMember())
            {
                if (!InteractionContext.Suppressed && target != null && _byTarget.TryGetValue(target, out var clientSurface))
                    clientSurface.Png = null;
                return;
            }
            if (!SessionGateway.IsBubbleLeader()) return;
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
            ObserveTextureRoute();
            if (!WorldReady) return;
            float scanInterval = (_pendingRefitCleans.Count != 0 || _surfaces.Count == 0) ? 0.5f : 2.0f;
            _scanTimer += dt;
            bool scan = _scanTimer >= scanInterval;
            if (scan)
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
            bool isLeader = SessionGateway.IsBubbleLeader();
            bool isMember = SessionGateway.IsBubbleMember();
            foreach (var surface in _surfaces.Values)
            {
                if (surface.Target == null) continue;
                if (scan && isMember && surface.NeedsBaseline && !surface.Gate.Pending &&
                    Time.unscaledTime >= surface.NextBaselineRetry && SessionGateway.IsGameplayConnected())
                {
                    RequestBaseline(surface); // read-only recovery, never resubmit a stroke
                    surface.NextBaselineRetry = Time.unscaledTime + 5f;
                }
                if (isLeader && surface.Dirty && Time.unscaledTime - surface.LastSent >= SendInterval) Flush(surface);
                if (isMember && _incoming.TryGetValue(surface.Key, out var incoming) && incoming.Ready != null &&
                    Apply(surface, incoming.Header, incoming.Ready)) _incoming.Remove(surface.Key);
            }
        }
        private const float SendInterval = 0.25f;
        private void Flush(Surface surface)
        {
            if (surface.NeedsCapture || surface.Png == null)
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
                            SessionGateway.Send(new DirtStateMsg { SceneIndex = surface.Id, SurfaceIndex = surface.Index,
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
            if (surface.Acks.Count == 0) Send(surface);
            else
            {
                foreach (var ack in new List<KeyValuePair<uint, KeyValuePair<uint, DirtOutcome>>>(surface.Acks))
                    Send(surface, ack.Key, ack.Value.Key, ack.Value.Value);
                surface.Acks.Clear();
            }
            // Only a scheduled flush consumes dirty work. Answering a baseline or duplicate
            // request broadcasts the current image but must not consume queued stroke receipts.
            surface.Dirty = false;
            surface.LastSent = Time.unscaledTime;
        }
        public void OnRequest(DirtRequestMsg msg)
        {
            if (!SessionGateway.IsBubbleLeader()) return;
            uint actor = SessionGateway.SenderNetId(); if (actor == 0) return;
            var surface = Bind(Find(msg.SceneIndex, msg.SurfaceIndex));
            if (surface == null)
            { SessionGateway.Send(new DirtStateMsg { SceneIndex = msg.SceneIndex, SurfaceIndex = msg.SurfaceIndex, Requester = actor, RequestId = msg.RequestId,
                Outcome = DirtOutcome.MissingObject }, DeliveryMethod.ReliableOrdered); return; }
            FinishPendingRefitClean(surface);
            if (msg.Action == DirtAction.Baseline) { Capture(surface); Send(surface); return; }
            var result = new Result();
            if (!surface.Operations.TryBegin(actor, msg.RequestId, result, out var previous))
            { if (surface.NeedsCapture || surface.Png == null) Capture(surface); Send(surface, actor, msg.RequestId, previous.Outcome); return; }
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
        private static void Send(Surface surface, uint actor = 0, uint request = 0, DirtOutcome outcome = DirtOutcome.Applied)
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
                SessionGateway.Send(msg, DeliveryMethod.ReliableOrdered);
            }
        }
        // BubbleAssign and raw texture chunks use separate reliable lanes. Fence buffered
        // bytes at a locally observed cut, without guessing who authored a later raw frame.
        private void ObserveTextureRoute()
        {
            var coop = CoopBehaviour.Instance;
            var client = coop?.Dedicated;
            var auth = coop?.Authority;
            bool assigned = client != null && auth?.HasBubbleAssignment == true;
            long ticket = client?.JoinTicket ?? 0;
            uint bubble = assigned ? auth.ActiveBubbleId : 0, epoch = assigned ? auth.ActiveBubbleEpoch : 0,
                leader = assigned ? auth.LeaderNetId : 0, local = assigned ? auth.LocalNetId : 0;
            if (ReferenceEquals(_textureClient, client) && _textureTicket == ticket && _textureBubble == bubble &&
                _textureEpoch == epoch && _textureLeader == leader && _textureLocal == local) return;
            bool producerChanged = !ReferenceEquals(_textureClient, client) || _textureTicket != ticket ||
                _textureBubble != bubble || _textureLeader != leader || _textureLocal != local;
            foreach (var surface in _surfaces.Values)
            {
                bool unconfirmed = producerChanged && surface.Gate.Pending;
                // Every simulator numbers its own textures, so the previous count cannot judge its images.
                if (producerChanged) surface.Gate.Clear();
                if (assigned && leader == local)
                {
                    // A stroke the departed simulator never confirmed is ours to publish now.
                    // A missing image alone may only mean that its baseline has not arrived yet.
                    if (unconfirmed) surface.Dirty = surface.NeedsCapture = true;
                }
                else if (assigned && surface.Dirty)
                {
                    // Our unsent strokes are not in the successor's texture; take its image instead.
                    // Without our last sent image, an identical answer still replaces those strokes.
                    surface.Png = null;
                    surface.Dirty = surface.NeedsCapture = false;
                    surface.Acks.Clear();
                    unconfirmed = true;
                }
                if (!unconfirmed && !_incoming.ContainsKey(surface.Key)) continue;
                surface.NextBaselineRetry = 0f;
                surface.NeedsBaseline = true;
            }
            _incoming.Clear();
            _textureClient = client; _textureTicket = ticket; _textureBubble = bubble;
            _textureEpoch = epoch; _textureLeader = leader; _textureLocal = local;
        }

        public void OnState(DirtStateMsg msg, NetPeer peer)
        {
            ObserveTextureRoute();
            if (!SessionGateway.IsBubbleMember() || !SessionGateway.IsFromServer(peer) || msg?.Png == null) return;
            long address = SurfaceKey(msg.SceneIndex, msg.SurfaceIndex);
            _surfaces.TryGetValue(address, out var surface);
            if (msg.Outcome == DirtOutcome.MissingObject || (msg.Outcome == DirtOutcome.Fault && msg.Png.Length == 0))
            {
                uint local = SessionGateway.LocalNetId();
                surface?.Gate.Cancel(msg.Requester, msg.RequestId, local);
                if (surface != null && msg.RequestId == 0 && msg.Requester == local)
                    surface.NeedsBaseline = false; // explicit terminal answer to our read-only baseline
                // A failed lookup or request does not supersede a complete authoritative texture.
                Plugin.Logger.LogWarning("[DirtSync] host outcome=" + msg.Outcome + " scene=" + msg.SceneIndex + " request=" + msg.RequestId); return;
            }
            if (surface != null && !Eligible(surface, msg)) return;
            _incoming.TryGetValue(address, out var incoming);
            if (incoming != null && unchecked((int)(msg.Revision - incoming.Header.Revision)) < 0) return;
            string key = msg.Revision + ":" + msg.Requester + ":" + msg.RequestId + ":" + (byte)msg.Outcome;
            // Each sender emits one zero-based, reliable ordered sequence per image. A repeated
            // first chunk starts a fresh image even when revision and receipt did not change.
            if (msg.Chunk == 0 && msg.Chunks >= 1 && msg.Chunks <= DirtStateMsg.MaxChunks &&
                msg.Png.Length > 0 && msg.Png.Length <= ushort.MaxValue)
                _incoming[address] = incoming = new Incoming { Key = key, Count = msg.Chunks, PartSize = msg.Png.Length };
            if (incoming == null || incoming.Key != key || incoming.Count != msg.Chunks ||
                incoming.Next != msg.Chunk || msg.Chunk >= msg.Chunks ||
                msg.Png.Length == 0 || msg.Png.Length > incoming.PartSize ||
                (msg.Chunk + 1 < msg.Chunks && msg.Png.Length != incoming.PartSize))
            {
                if (incoming?.Ready != null) return;
                _incoming.Remove(address);
                if (surface != null) surface.NeedsBaseline = true;
                return;
            }
            incoming.Next++;
            incoming.Header = msg;
            byte[] complete = incoming.Chunks.Add(key, msg.Chunk, msg.Chunks, msg.Png);
            if (complete == null) return;
            incoming.Ready = complete;
            if (surface != null) surface.NeedsBaseline = false;
            if (WorldReady && surface != null && Apply(surface, msg, complete)) _incoming.Remove(address);
        }
        private bool Eligible(Surface surface, DirtStateMsg msg) => unchecked((int)(msg.Revision - surface.Gate.Version)) >= 0 &&
            (!surface.Gate.Pending || (msg.Requester == SessionGateway.LocalNetId() && msg.RequestId == surface.Gate.PendingRequest));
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
            surface.Gate.Receive(msg.Revision, msg.Revision, msg.Requester, msg.RequestId, SessionGateway.LocalNetId(), out var semantic, out var pose);
            surface.Revision = msg.Revision; surface.Png = png; // No interaction diagnostics for state/echo/baseline.
            return true;
        }
        internal void RemoveVessel(GameObject body, IEnumerable<int> sceneIndices)
        {
            if (body != null)
            {
                var cleanables = body.GetComponentsInChildren<CleanableObject>(true);
                for (int i = 0; i < cleanables.Length; i++)
                {
                    var c = cleanables[i];
                    if (c == null) continue;
                    if (_byTarget.TryGetValue(c, out var surface))
                    {
                        _byTarget.Remove(c);
                        if (_surfaces.TryGetValue(surface.Key, out var current))
                        {
                            if (ReferenceEquals(current, surface))
                            {
                                _surfaces.Remove(surface.Key);
                                _incoming.Remove(surface.Key);
                                _pendingRefitCleans.Remove(surface.Key);
                            }
                        }
                        else
                        {
                            _incoming.Remove(surface.Key);
                            _pendingRefitCleans.Remove(surface.Key);
                        }
                    }
                }
            }
            if (sceneIndices == null) return;
            var removedIds = new HashSet<int>(sceneIndices);
            if (removedIds.Count == 0) return;

            var surfaceKeys = new List<long>();
            foreach (var kv in _surfaces)
            {
                if (removedIds.Contains((int)(kv.Key >> 32)))
                    surfaceKeys.Add(kv.Key);
            }
            for (int i = 0; i < surfaceKeys.Count; i++)
            {
                long key = surfaceKeys[i];
                if (_surfaces.TryGetValue(key, out var surface) && !ReferenceEquals(surface.Target, null))
                    _byTarget.Remove(surface.Target);
                _surfaces.Remove(key);
            }

            var incomingKeys = new List<long>();
            foreach (var key in _incoming.Keys)
                if (removedIds.Contains((int)(key >> 32))) incomingKeys.Add(key);
            for (int i = 0; i < incomingKeys.Count; i++)
                _incoming.Remove(incomingKeys[i]);

            _pendingRefitCleans.RemoveWhere(key => removedIds.Contains((int)(key >> 32)));
        }

        public void Clear()
        {
            _surfaces.Clear(); _byTarget.Clear(); _incoming.Clear(); _pendingRefitCleans.Clear();
            _textureClient = null; _textureTicket = 0; _textureBubble = _textureEpoch = _textureLeader = _textureLocal = 0;
            _nextRequest = 0; _scanTimer = 0; LastAction = "—";
        }

        internal void ApplyRefitClean(int scene, int index)
        {
            if (!SessionGateway.IsBubbleLeader()) return;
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
