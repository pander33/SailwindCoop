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
    /// <summary>Committed chart data belongs to the host map instance; preview/camera stay local.</summary>
    public sealed partial class ChartSync
    {
        public static ChartSync Instance { get; private set; }
        private readonly CoopNet _classicTransport;
        private readonly NetClock _clock;
        private sealed class Document
        {
            internal MapChart Map;
            internal DeckRoute Deck;
            internal int Id, Prefab;
            internal uint Revision = 1, DrawOrder;
            internal bool ProjectionPending, NeedsScopedBaseline;
            internal bool LocallyAuthored;
            internal ulong AuthorSession;
            internal uint AuthorBubble, AuthorEpoch;
            internal readonly Dictionary<object, ulong> Ids = new Dictionary<object, ulong>();
            internal readonly Dictionary<ulong, ChartMark> Marks = new Dictionary<ulong, ChartMark>();
            internal readonly OperationLedger<ChartRequestMsg> Operations = new OperationLedger<ChartRequestMsg>();
            internal readonly ItemStateGate Gate = new ItemStateGate();
        }
        private sealed class Incoming
        {
            internal readonly ChunkAccumulator<ChartMark> Chunks = new ChunkAccumulator<ChartMark>();
            internal ChartStateMsg Header;
            internal ChartMark[] Ready;
            internal string Key;
        }
        private readonly Dictionary<int, Document> _documents = new Dictionary<int, Document>();
        private readonly Dictionary<MapChart, Document> _byMap = new Dictionary<MapChart, Document>();
        private readonly List<MapChart> _mapScratch = new List<MapChart>(8);
        private readonly Dictionary<int, Incoming> _incoming = new Dictionary<int, Incoming>();
        private readonly Dictionary<MapChart, Dictionary<object, ChartMark>> _waitingInput = new Dictionary<MapChart, Dictionary<object, ChartMark>>();
        private readonly Dictionary<uint, RemoteCursor> _cursors = new Dictionary<uint, RemoteCursor>();
        private uint _nextMark, _nextRequest;
        private float _scanTimer;

        private const byte FlagColorMask = 0xE0;
        private const int FlagColorShift = 5;
        private const int CursorHistoryCap = 16;

        private struct CursorSample
        {
            internal double Tick;
            internal Vector2 Pos;
            internal Vector2 Vel;
            internal Vector2 StartPos;
            internal bool Drawing;
        }

        private sealed class RemoteCursor
        {
            internal int MapId, Prefab;
            internal byte Flags;
            internal Vector2 TargetPos, SmoothedPos, StartPos;
            internal bool HasSmoothed;
            internal float UpdatedAt;
            internal readonly CursorSample[] Samples = new CursorSample[CursorHistoryCap];
            internal int SampleHead, SampleCount;
            internal double LastSampleTick;
            internal GameObject StylusGo;
            internal GameObject ProtractorGo;
            internal GameObject PreviewGo;
            internal LineRenderer PreviewLine;
            internal Renderer StylusRenderer;
        }

        private static readonly AccessTools.FieldRef<MapTableCamera, bool> MapTrackMouseRef = InitChartFieldRef<MapTableCamera, bool>("trackMouse");
        private static readonly AccessTools.FieldRef<MapTableCamera, bool> MapProtActiveRef = InitChartFieldRef<MapTableCamera, bool>("protActive");
        private static readonly AccessTools.FieldRef<MapChart, bool> ChartDrawingLineRef = InitChartFieldRef<MapChart, bool>("drawingLine");
        private static readonly AccessTools.FieldRef<MapChart, ChartLine> ChartCurrentLineRef = InitChartFieldRef<MapChart, ChartLine>("currentLine");
        private static readonly AccessTools.FieldRef<MapChart, Transform> ChartOriginalParentRef = InitChartFieldRef<MapChart, Transform>("originalParent");
        private static readonly AccessTools.FieldRef<MapChart, Vector3> ChartOriginalLocalPosRef = InitChartFieldRef<MapChart, Vector3>("originalLocalPos");
        private static readonly AccessTools.FieldRef<MapChart, Quaternion> ChartOriginalLocalRotRef = InitChartFieldRef<MapChart, Quaternion>("originalLocalRot");

        private static AccessTools.FieldRef<T, TField> InitChartFieldRef<T, TField>(string name)
        {
            try { return AccessTools.FieldRefAccess<T, TField>(name); }
            catch { return null; }
        }

        private static readonly FieldInfo MapTrackMouseField = AccessTools.Field(typeof(MapTableCamera), "trackMouse");
        private static readonly FieldInfo MapProtActiveField = AccessTools.Field(typeof(MapTableCamera), "protActive");
        private static readonly FieldInfo ChartDrawingLineField = AccessTools.Field(typeof(MapChart), "drawingLine");
        private static readonly FieldInfo ChartCurrentLineField = AccessTools.Field(typeof(MapChart), "currentLine");
        private static readonly FieldInfo ChartOriginalParentField = AccessTools.Field(typeof(MapChart), "originalParent");
        private static readonly FieldInfo ChartOriginalLocalPosField = AccessTools.Field(typeof(MapChart), "originalLocalPos");
        private static readonly FieldInfo ChartOriginalLocalRotField = AccessTools.Field(typeof(MapChart), "originalLocalRot");
        private static Material _sharedCursorMat;
        private static Material _sharedStylusMat;
        private static Material _sharedQuillMat;
        private static Material _sharedProtractorMat;

        private bool _localCursorActive;
        private int _localCursorMapId;
        private int _localCursorPrefab;
        private byte _lastCursorFlags;
        private Vector2 _lastCursorPos;
        private Vector2 _lastCursorStart;
        private float _lastCursorSendAt;
        private float _cursorRetrySendAt;
        public string LastAction { get; private set; } = "—";
        private bool IsConnectedSession => SessionGateway.IsGameplayConnected();

        public ChartSync(NetClock clock) : this(null, clock) { }
        public ChartSync(CoopNet net, NetClock clock) { _classicTransport = net; _clock = clock; Instance = this; }

        private CoopNet ClassicHost => CoopBehaviour.Instance?.HasDedicatedSceneOrTransition != true &&
            CoopNet.IsP2PHost(_classicTransport) ? _classicTransport : null;
        internal bool Prepare(MapChart map) {
            if (!IsConnectedSession) return true;
            var doc=Bind(map);
            if (!DeckMode) return true;
            if (doc==null) {
                var root=MapRootOf(map);
                var save=root!=null ? root.Getsaveable() : null;
                if(save==null || !ItemOwnership.IsPublicOrdinary(save.instanceId) || !ItemSync.Instance.IsPotentialDeckChart(root)) return true;
                DeckWaitNotice(); return false;
            }
            if (!ItemOwnership.IsPublicOrdinary(doc.Id)) return true;
            if (!LocalDeck(doc,out var f)) { if (!ItemSync.Instance.IsPotentialDeckChart(MapRootOf(doc.Map)))return true; DeckWaitNotice(); return false; }
            if (doc.Deck?.Accepted!=null && LocalWitness(f,doc.Deck.Accepted)) return true;
            PollDeck(doc); DeckWaitNotice(); return false;
        }
        internal static Dictionary<object, ChartMark> Capture(MapChart map)
        {
            var result = new Dictionary<object, ChartMark>();
            if (map?.chartData == null) return result;
            if (map.chartData.lines != null) foreach (var line in map.chartData.lines) if (line != null)
                result[line] = new ChartMark { X = line.startX, Y = line.startY, EndX = line.endX, EndY = line.endY, Color = line.color };
            if (map.chartData.points != null) foreach (var point in map.chartData.points) if (point != null)
                result[point] = new ChartMark { Point = true, X = point.posX, Y = point.posY };
            return result;
        }
        private static bool Same(ChartMark a, ChartMark b) => a.Point == b.Point && a.X.Equals(b.X) && a.Y.Equals(b.Y) &&
            a.EndX.Equals(b.EndX) && a.EndY.Equals(b.EndY) && a.Color == b.Color;
        private Document Bind(MapChart map)
        {
            if (map == null || map.chartData == null) return null;
            if (_byMap.TryGetValue(map, out var cached) && cached.Map == map &&
                _documents.TryGetValue(cached.Id, out var activeDoc) && ReferenceEquals(activeDoc, cached))
            {
                if (cached.ProjectionPending)
                    Replace(cached, cached.Marks.Values.OrderBy(m => m.Order).ToArray());
                return cached;
            }
            Transform origParent = ChartOriginalParentRef != null
                ? ChartOriginalParentRef(map)
                : (ChartOriginalParentField != null ? ChartOriginalParentField.GetValue(map) as Transform : ItemComponents.Read<Transform>(map, "originalParent"));
            var root = origParent != null ? origParent.GetComponent<ShipItem>() : map.GetComponentInParent<ShipItem>();
            int id, prefab;
            if (root == null || ItemSync.Instance == null || !ItemSync.Instance.TrySharedIdentity(root, out id, out prefab)) return null;
            if (_documents.TryGetValue(id, out var existing))
            {
                if (existing.Prefab != prefab) return null;
                bool rebound = !ReferenceEquals(existing.Map, map);
                if (rebound && !ReferenceEquals(existing.Map, null))
                {
                    _byMap.Remove(existing.Map);
                    _waitingInput.Remove(existing.Map);
                }
                existing.Map = map;
                _byMap[map] = existing;
                if (DeckMode && rebound) existing.Deck=null;
                if (!DeckMode && (rebound || existing.ProjectionPending))
                    Replace(existing, existing.Marks.Values.OrderBy(m => m.Order).ToArray());
                if (!DeckMode && rebound && SessionGateway.IsBubbleMember())
                    RequestChartBaseline(existing);
                else if (!DeckMode && rebound && CanPublishRetainedChart(existing))
                    Send(existing, null);
                return existing;
            }
            var doc = new Document { Map = map, Id = id, Prefab = prefab };
            var initial = _waitingInput.TryGetValue(map, out var waiting) ? waiting : Capture(map);
            foreach (var pair in initial)
            {
                var mark = pair.Value; mark.Id = ++doc.DrawOrder; mark.Order = doc.DrawOrder;
                doc.Ids[pair.Key] = mark.Id; doc.Marks[mark.Id] = mark;
            }
            _documents[id] = doc;
            _byMap[map] = doc;
            if (DeckMode) return doc;
            if (SessionGateway.IsBubbleLeader())
            {
                RememberLocalChartBaseline(doc);
                Send(doc, null);
            }
            else if (SessionGateway.IsBubbleMember()) RequestChartBaseline(doc);
            return doc;
        }

        private static void RememberLocalChartBaseline(Document doc)
        {
            var coop = CoopBehaviour.Instance;
            doc.LocallyAuthored = true;
            doc.AuthorSession = SessionGateway.IsDedicatedActive ? coop?.Dedicated?.SessionId ?? 0UL : 0UL;
            doc.AuthorBubble = coop?.Authority?.ActiveBubbleId ?? 0u;
            doc.AuthorEpoch = coop?.Authority?.ActiveBubbleEpoch ?? 0u;
        }

        private bool CanPublishRetainedChart(Document doc)
        {
            if (!doc.LocallyAuthored || !SessionGateway.IsBubbleLeader()) return false;
            if (!SessionGateway.IsDedicatedActive) return ClassicHost != null;
            var coop = CoopBehaviour.Instance;
            var authority = coop?.Authority;
            return doc.AuthorSession != 0 && doc.AuthorSession == coop?.Dedicated?.SessionId &&
                authority?.HasBubbleAssignment == true &&
                doc.AuthorBubble == authority.ActiveBubbleId && doc.AuthorEpoch == authority.ActiveBubbleEpoch;
        }

        private void RequestChartBaseline(Document doc) => SessionGateway.Send(new ChartRequestMsg
        {
            InstanceId = doc.Id, PrefabIndex = doc.Prefab, Action = ChartAction.Baseline,
        }, DeliveryMethod.ReliableOrdered);

        internal void OnScopedChartRouteChanged(bool producerChanged, bool isLeader,
            uint oldBubble, uint oldEpoch, uint newBubble, uint newEpoch)
        {
            _incoming.Clear();
            _waitingInput.Clear();
            foreach (var doc in _documents.Values)
            {
                doc.Deck=null;
                if (producerChanged)
                {
                    doc.Gate.Clear();
                    doc.Operations.Clear();
                }
                else
                {
                    uint me = SessionGateway.LocalNetId();
                    doc.Gate.Cancel(me, doc.Gate.PendingRequest, me);
                    if (isLeader && doc.LocallyAuthored && doc.AuthorBubble == oldBubble && doc.AuthorEpoch == oldEpoch)
                        doc.AuthorEpoch = newEpoch;
                }
                doc.NeedsScopedBaseline = !isLeader;
            }
        }

        public void Tick(float dt)
        {
            if (!IsConnectedSession || !GameState.playing || GameState.currentlyLoading) return;
            _scanTimer += dt;
            if (_scanTimer < 0.5f) return;
            _scanTimer = 0;
            ItemSync.Instance.CollectSharedMaps(_mapScratch);
            for (int i = 0; i < _mapScratch.Count; i++)
            {
                var map = _mapScratch[i];
                var doc = Bind(map); if (doc == null) continue;
                if (DeckMode) { PollDeck(doc); continue; }
                if (doc.NeedsScopedBaseline && SessionGateway.IsBubbleMember())
                {
                    doc.NeedsScopedBaseline = false;
                    RequestChartBaseline(doc);
                }
                if (_waitingInput.TryGetValue(map, out var before)) { _waitingInput.Remove(map); NotifyChanged(map, before); }
                if (_incoming.TryGetValue(doc.Id, out var incoming) && incoming.Ready != null)
                { Apply(doc, incoming.Header, incoming.Ready); _incoming.Remove(doc.Id); }
            }
            _mapScratch.Clear();
        }
        private ulong NewMark()
        { if (DeckMode) { ulong id; do { id=BitConverter.ToUInt64(Guid.NewGuid().ToByteArray(),0); } while(id==0); return id; } if (++_nextMark == 0) ++_nextMark; return ((ulong)SessionGateway.LocalNetId() << 32) | _nextMark; }
        internal void NotifyChanged(MapChart map, Dictionary<object, ChartMark> before)
        {
            if (InteractionContext.Suppressed || !IsConnectedSession || map == null || before == null) return;
            var after = Capture(map);
            var doc = Bind(map);
            if (doc == null) { if (!_waitingInput.ContainsKey(map)) _waitingInput[map] = before; return; }
            bool changed = false;
            foreach (var pair in after)
            {
                if (before.TryGetValue(pair.Key, out var old) && Same(old, pair.Value)) continue;
                var mark = pair.Value;
                if (!before.ContainsKey(pair.Key) || !doc.Ids.TryGetValue(pair.Key, out mark.Id)) mark.Id = NewMark();
                doc.Ids[pair.Key] = mark.Id;
                Submit(doc, ChartAction.Upsert, mark); changed = true;
            }
            foreach (var pair in before)
                if (!after.ContainsKey(pair.Key) && doc.Ids.TryGetValue(pair.Key, out ulong id))
                { Submit(doc, ChartAction.Remove, new ChartMark { Id = id }); changed = true; }
            if (changed)
            {
                if (DeckMode && doc.Deck?.Accepted!=null) Replace(doc,doc.Marks.Values.OrderBy(x=>x.Order).ToArray());
                LastAction = "out chart map=" + doc.Id;
                PlayerActionSoundSync.Instance?.NotifyLocal(PlayerSoundKind.ChartWrite);
            }
        }
        private void Submit(Document doc, ChartAction action, ChartMark mark)
        {
            if (DeckMode) { if (LocalDeck(doc,out var f) && doc.Deck?.Accepted!=null && LocalWitness(f,doc.Deck.Accepted) && doc.Deck.Edits.Count<128) { doc.Deck.Edits.Enqueue(new KeyValuePair<ChartAction,ChartMark>(action,mark)); PollDeck(doc); } return; }
            if (SessionGateway.IsBubbleLeader())
            { Update(doc, action, mark); Send(doc, null); return; }
            if (!SessionGateway.IsBubbleMember()) return;
            if (++_nextRequest == 0) ++_nextRequest; doc.Gate.Begin(_nextRequest);
            SessionGateway.Send(new ChartRequestMsg { InstanceId = doc.Id, PrefabIndex = doc.Prefab, RequestId = _nextRequest, Action = action, Mark = mark }, DeliveryMethod.ReliableOrdered);
        }
        private static bool Update(Document doc, ChartAction action, ChartMark mark)
        {
            if (action == ChartAction.Remove)
            { if (!doc.Marks.Remove(mark.Id)) return false; doc.Revision++; return true; }
            if (action != ChartAction.Upsert) return false;
            if (doc.Marks.TryGetValue(mark.Id, out var previous))
            { if (Same(previous, mark)) return false; mark.Order = previous.Order; }
            else mark.Order = ++doc.DrawOrder;
            doc.Marks[mark.Id] = mark; doc.Revision++; return true;
        }
        public void OnRequest(ChartRequestMsg msg, NetPeer peer)
        {
            if (!SessionGateway.IsBubbleLeader()) return;
            uint actor = SessionGateway.SenderNetId(); if (actor == 0) return;
            var item = ItemSync.Instance.HostFindItem(msg.InstanceId, msg.PrefabIndex) as ShipItemFoldable;
            var doc = item != null ? Bind(item.mapChart) : null;
            if (doc == null && msg.Action == ChartAction.Baseline &&
                _documents.TryGetValue(msg.InstanceId, out var retained) && retained.Prefab == msg.PrefabIndex &&
                CanPublishRetainedChart(retained) &&
                ItemSync.Instance?.HasEvictedSharedChartIdentity(msg.InstanceId, msg.PrefabIndex) == true)
            {
                // Read-only reply from the same authority and exact unloaded
                // identity. A normal Upsert/Remove still needs the real map.
                Send(retained, peer);
                return;
            }
            if (doc == null)
            { SessionGateway.Send(new ChartStateMsg { InstanceId = msg.InstanceId, PrefabIndex = msg.PrefabIndex, Requester = actor, RequestId = msg.RequestId, Missing = true }, DeliveryMethod.ReliableOrdered); return; }
            if (msg.Action == ChartAction.Baseline) { Send(doc, peer); return; }
            if (doc.Operations.TryBegin(actor, msg.RequestId, msg, out var previous) && Update(doc, msg.Action, msg.Mark))
            { Replace(doc, doc.Marks.Values.OrderBy(m => m.Order).ToArray()); LastAction = "in chart map=" + doc.Id + " actor=" + actor; }
            Send(doc, null, actor, msg.RequestId);
        }
        private void Send(Document doc, NetPeer peer, uint actor = 0, uint request = 0)
        {
            var marks = doc.Marks.Values.OrderBy(m => m.Order).ToArray();
            int chunks = Math.Max(1, (marks.Length + 127) / 128);
            if (chunks > ChartStateMsg.MaxChunks) throw new System.IO.InvalidDataException("chart document exceeds chunk format");
            for (int i = 0; i < chunks; i++)
            {
                var msg = new ChartStateMsg { InstanceId = doc.Id, PrefabIndex = doc.Prefab, Revision = doc.Revision, Requester = actor,
                    RequestId = request, Chunk = (ushort)i, Chunks = (ushort)chunks, Marks = marks.Skip(i * 128).Take(128).ToArray() };
                SessionGateway.Send(msg, DeliveryMethod.ReliableOrdered);
            }
        }
        public void OnState(ChartStateMsg msg, NetPeer peer)
        {
            if (!SessionGateway.IsBubbleMember() || !SessionGateway.IsFromServer(peer)) return;
            uint myNetId = SessionGateway.LocalNetId();
            if (_documents.TryGetValue(msg.InstanceId, out var doc))
            {
                if (msg.Missing) { Apply(doc, msg, Array.Empty<ChartMark>()); _incoming.Remove(msg.InstanceId); return; }
                if (doc.Prefab != msg.PrefabIndex || unchecked((int)(msg.Revision - doc.Gate.Version)) < 0) return;
                if (doc.Gate.Pending && (msg.Requester != myNetId || msg.RequestId != doc.Gate.PendingRequest)) return;
            }
            if (!_incoming.TryGetValue(msg.InstanceId, out var incoming)) _incoming[msg.InstanceId] = incoming = new Incoming();
            string key = msg.Revision + ":" + msg.Requester + ":" + msg.RequestId;
            if (incoming.Header != null && unchecked((int)(msg.Revision - incoming.Header.Revision)) < 0) return;
            if (incoming.Key != key) { incoming.Key = key; incoming.Ready = null; }
            incoming.Header = msg;
            var complete = incoming.Chunks.Add(key, msg.Chunk, msg.Chunks, msg.Marks);
            if (complete == null) return;
            if (doc == null) { incoming.Header = msg; incoming.Ready = complete; return; }
            Apply(doc, msg, complete); _incoming.Remove(msg.InstanceId);
        }
        private void Apply(Document doc, ChartStateMsg msg, ChartMark[] marks)
        {
            uint myNetId = SessionGateway.LocalNetId();
            if (msg.Missing)
            {
                // Clear the matching technical failure without inventing replacement chart contents.
                doc.Gate.Cancel(msg.Requester, msg.RequestId, myNetId);
                Plugin.Logger.LogWarning("[ChartSync] Missing host map id=" + msg.InstanceId + " request=" + msg.RequestId); return;
            }
            if (!doc.Gate.Receive(msg.Revision, msg.Revision, msg.Requester, msg.RequestId, myNetId, out var changed, out var pose)) return;
            doc.Revision = msg.Revision;
            doc.Marks.Clear();
            foreach (var mark in marks)
            {
                doc.Marks[mark.Id] = mark;
                if (mark.Order > doc.DrawOrder) doc.DrawOrder = mark.Order;
            }
            Replace(doc, marks);
        }
        private static void Replace(Document doc, ChartMark[] marks)
        {
            // A document can receive current authoritative marks while the Unity
            // map is unloaded. The scene binding is disposable, not the document.
            var map = doc.Map;
            if (map == null || map.chartData == null)
            {
                doc.Ids.Clear();
                doc.ProjectionPending = true;
                return;
            }
            doc.ProjectionPending = false;
            var chart = map.chartData;
            var current = Capture(map).Values.ToArray(); bool visualChanged = current.Length != marks.Length;
            if (!visualChanged) for (int i = 0; i < marks.Length; i++) if (!Same(current[i], marks[i])) { visualChanged = true; break; }
            chart.lines = new List<ChartLine>(); chart.points = new List<ChartPoint>(); doc.Ids.Clear();
            foreach (var mark in marks.OrderBy(m => m.Order))
            {
                object value;
                if (mark.Point) { var point = new ChartPoint { posX = mark.X, posY = mark.Y }; chart.points.Add(point); value = point; }
                else { var line = new ChartLine { startX = mark.X, startY = mark.Y, endX = mark.EndX, endY = mark.EndY, color = mark.Color }; chart.lines.Add(line); value = line; }
                doc.Ids[value] = mark.Id; if (mark.Order > doc.DrawOrder) doc.DrawOrder = mark.Order;
            }
            ChartLine currentLine = ChartCurrentLineRef != null
                ? ChartCurrentLineRef(map)
                : (ChartCurrentLineField != null ? ChartCurrentLineField.GetValue(map) as ChartLine : ItemComponents.Read<ChartLine>(map, "currentLine"));
            if (currentLine == null) chart.tempLine = null;
            if (visualChanged && map.chartRenderer != null && map.chartRenderer.material.mainTexture is RenderTexture)
            {
                map.UpdateTexture();
                // The game's chart renderer is shared. Finish this target before a second
                // document/preview reassigns its camera target in the same frame.
                MapChartTextureRenderer.instance?.renderCam?.Render();
            }
        }
        public void Clear()
        {
            ClearAllCursors();
            ResetLocalCursorState();
            _lastCursorPos = Vector2.zero;
            _lastCursorStart = Vector2.zero;
            _lastCursorSendAt = 0f;
            _cursorRetrySendAt = 0f;
            _documents.Clear(); _byMap.Clear(); _mapScratch.Clear(); _incoming.Clear(); _waitingInput.Clear(); _nextMark = _nextRequest = 0; _scanTimer = 0; LastAction = "—";
        }

        private void ResetLocalCursorState()
        {
            _localCursorActive = false;
            _localCursorMapId = 0;
            _localCursorPrefab = 0;
            _lastCursorFlags = 0;
        }

        internal void RemoveActor(uint actorNetId)
        {
            if (actorNetId == 0) return;
            if (_cursors.TryGetValue(actorNetId, out var c))
            {
                DestroyCursorVisuals(c);
                _cursors.Remove(actorNetId);
            }
        }

        private bool AcceptCursorIngress(ChartCursorMsg msg, NetPeer peer)
        {
            // WorldServer already relays within the current bubble; never relay a second time.
            if (SessionGateway.IsFromServer(peer)) return true;
            var classic = ClassicHost;
            if (classic == null) return false;
            uint actor = classic.PlayerNetIdForPeer(peer);
            if (actor == 0) return false;
            msg.ActorNetId = actor;
            DeliveryMethod relayMode = (msg.Flags & ChartCursorMsg.Active) == 0
                ? DeliveryMethod.ReliableOrdered
                : DeliveryMethod.Unreliable;
            classic.RelayExcept(msg, peer, relayMode);
            return true;
        }

        public void OnCursor(ChartCursorMsg msg, NetPeer peer)
        {
            if (msg == null || !IsConnectedSession || !AcceptCursorIngress(msg, peer)) return;

            if (DeckMode && (msg.DeckScope==null || !_documents.TryGetValue(msg.InstanceId,out var target) || !LocalDeck(target,out var basis) || !LocalWitness(basis,msg.DeckScope) || target.Deck?.Accepted?.Witness(msg.DeckScope)!=true)) return;
            if (msg.ActorNetId == 0 || msg.ActorNetId == SessionGateway.LocalNetId()) return;
            if ((msg.Flags & ChartCursorMsg.Active) == 0)
            {
                RemoveActor(msg.ActorNetId);
                return;
            }

            if (!_cursors.TryGetValue(msg.ActorNetId, out var cursor))
                _cursors[msg.ActorNetId] = cursor = new RemoteCursor();

            bool mapChanged = cursor.MapId != msg.InstanceId;
            cursor.MapId = msg.InstanceId;
            cursor.Prefab = msg.PrefabIndex;
            cursor.Flags = msg.Flags;
            if ((msg.Flags & ChartCursorMsg.DrawingPreview) != 0)
                cursor.StartPos = new Vector2(Mathf.Clamp(msg.StartX, -2f, 2f), Mathf.Clamp(msg.StartY, -2f, 2f));
            if ((msg.Flags & ChartCursorMsg.OnPaper) != 0)
            {
                if (mapChanged)
                {
                    cursor.SampleCount = 0;
                    cursor.SampleHead = 0;
                    cursor.HasSmoothed = false;
                }
                Vector2 pos = new Vector2(Mathf.Clamp(msg.X, -2f, 2f), Mathf.Clamp(msg.Y, -2f, 2f));
                cursor.TargetPos = pos;
                double sampleTick;
                var players = Runtime.CoopBehaviour.Instance?.Players;
                if (players != null && players.TryGetAvatarPlaybackTick(msg.ActorNetId, out double avatarTick))
                {
                    sampleTick = avatarTick + Mathf.Clamp(players.InterpDelayMs, 75f, 110f);
                }
                else
                {
                    double halfRtt = _clock.HasSample ? _clock.RttMs * 0.5 : 25.0;
                    sampleTick = _clock.ServerTimeMs - halfRtt;
                }
                PushCursorSample(cursor, sampleTick, pos, cursor.StartPos, (msg.Flags & ChartCursorMsg.DrawingPreview) != 0);
                if (!cursor.HasSmoothed)
                {
                    cursor.SmoothedPos = pos;
                    cursor.HasSmoothed = true;
                }
            }
            else
            {
                cursor.HasSmoothed = false;
                cursor.SampleCount = 0;
                cursor.SampleHead = 0;
            }
            cursor.UpdatedAt = Time.unscaledTime;
        }

        private static void PushCursorSample(RemoteCursor c, double tick, Vector2 pos, Vector2 startPos, bool drawing)
        {
            if (c.SampleCount > 0 && tick <= c.LastSampleTick)
                tick = c.LastSampleTick + 1.0;

            Vector2 vel = Vector2.zero;
            if (c.SampleCount > 0)
            {
                int prevIdx = (c.SampleHead - 1 + CursorHistoryCap) % CursorHistoryCap;
                ref CursorSample prev = ref c.Samples[prevIdx];
                double dtSec = (tick - prev.Tick) / 1000.0;
                if (dtSec > 0.001 && dtSec < 0.45)
                {
                    vel = (pos - prev.Pos) / (float)dtSec;
                    if (vel.sqrMagnitude > 36f) vel = vel.normalized * 6f;
                    // Smooth midpoint velocity on previous sample for C1 cubic Hermite spline.
                    if (c.SampleCount >= 2)
                    {
                        int prevPrevIdx = (c.SampleHead - 2 + CursorHistoryCap) % CursorHistoryCap;
                        ref CursorSample prevPrev = ref c.Samples[prevPrevIdx];
                        double spanSec = (tick - prevPrev.Tick) / 1000.0;
                        if (spanSec > 0.002 && spanSec < 0.7)
                        {
                            Vector2 central = (pos - prevPrev.Pos) / (float)spanSec;
                            if (central.sqrMagnitude > 36f) central = central.normalized * 6f;
                            prev.Vel = central;
                        }
                    }
                }
            }

            c.Samples[c.SampleHead] = new CursorSample
            {
                Tick = tick,
                Pos = pos,
                Vel = vel,
                StartPos = startPos,
                Drawing = drawing,
            };
            c.SampleHead = (c.SampleHead + 1) % CursorHistoryCap;
            if (c.SampleCount < CursorHistoryCap) c.SampleCount++;
            c.LastSampleTick = tick;
        }

        private bool EvaluateBufferedCursor(uint actorNetId, RemoteCursor c, out Vector2 pos, out Vector2 startPos)
        {
            startPos = c.StartPos;
            if (c.SampleCount == 0)
            {
                pos = c.TargetPos;
                return false;
            }
            if (c.SampleCount == 1)
            {
                int only = (c.SampleHead - 1 + CursorHistoryCap) % CursorHistoryCap;
                pos = c.Samples[only].Pos;
                if (c.Samples[only].Drawing) startPos = c.Samples[only].StartPos;
                return true;
            }

            double evalTick;
            var players = Runtime.CoopBehaviour.Instance?.Players;
            if (players != null && players.TryGetAvatarPlaybackTick(actorNetId, out double avatarTick))
                evalTick = avatarTick;
            else
                evalTick = _clock.ServerTimeMs - 90.0;

            int oldestIdx = (c.SampleHead - c.SampleCount + CursorHistoryCap) % CursorHistoryCap;
            int newestIdx = (c.SampleHead - 1 + CursorHistoryCap) % CursorHistoryCap;
            double oldestTick = c.Samples[oldestIdx].Tick;
            double newestTick = c.Samples[newestIdx].Tick;

            if (evalTick <= oldestTick)
            {
                pos = c.Samples[oldestIdx].Pos;
                if (c.Samples[oldestIdx].Drawing) startPos = c.Samples[oldestIdx].StartPos;
                return true;
            }
            if (evalTick >= newestTick)
            {
                pos = c.Samples[newestIdx].Pos;
                if (c.Samples[newestIdx].Drawing) startPos = c.Samples[newestIdx].StartPos;
                return true;
            }

            for (int k = 0; k < c.SampleCount - 1; k++)
            {
                int i0 = (oldestIdx + k) % CursorHistoryCap;
                int i1 = (oldestIdx + k + 1) % CursorHistoryCap;
                ref readonly CursorSample s0 = ref c.Samples[i0];
                ref readonly CursorSample s1 = ref c.Samples[i1];
                if (evalTick > s1.Tick) continue;

                double spanMs = s1.Tick - s0.Tick;
                if (spanMs <= 0.01)
                {
                    pos = s1.Pos;
                    return true;
                }
                float t = Mathf.Clamp01((float)((evalTick - s0.Tick) / spanMs));
                float dtSec = (float)(spanMs / 1000.0);
                float t2 = t * t;
                float t3 = t2 * t;
                float h00 = 2f * t3 - 3f * t2 + 1f;
                float h10 = t3 - 2f * t2 + t;
                float h01 = -2f * t3 + 3f * t2;
                float h11 = t3 - t2;
                pos = h00 * s0.Pos + h10 * dtSec * s0.Vel + h01 * s1.Pos + h11 * dtSec * s1.Vel;
                if (s1.Drawing) startPos = s1.StartPos;
                else if (s0.Drawing) startPos = s0.StartPos;
                return true;
            }

            pos = c.Samples[newestIdx].Pos;
            return true;
        }

        internal void TickCursors(float unscaledDt)
        {
            if (!IsConnectedSession)
            {
                ResetLocalCursorState();
                ClearAllCursors();
                return;
            }
            if (!GameState.playing || GameState.currentlyLoading)
            {
                if (_localCursorActive) SendCursorOff();
                ClearAllCursors();
                return;
            }

            SampleLocalCursor();
            UpdateRemoteCursors(unscaledDt);
        }

        internal bool TryGetNavigatorPose(
            uint actorNetId,
            Vector3 avatarWorldPos,
            out Vector3 rightHandWorld,
            out Vector3 leftHandWorld,
            out Vector3 lookWorld,
            out bool hasRight)
        {
            rightHandWorld = Vector3.zero;
            leftHandWorld = Vector3.zero;
            lookWorld = Vector3.zero;
            hasRight = false;

            if (actorNetId == 0 || !_cursors.TryGetValue(actorNetId, out var c)) return false;
            if ((c.Flags & ChartCursorMsg.Active) == 0 || Time.unscaledTime - c.UpdatedAt > 2.5f) return false;
            var doc = ResolveDocument(c.MapId);
            var map = doc?.Map;
            var foldable = MapRootOf(map);
            if (map == null || foldable == null || foldable.amount >= 1f) return false;

            float avgScale = AvgChartScale(map.transform);
            hasRight = (c.Flags & ChartCursorMsg.OnPaper) != 0;
            Vector2 target2D = hasRight && EvaluateBufferedCursor(actorNetId, c, out Vector2 evalPos, out _)
                ? evalPos
                : (c.HasSmoothed ? c.SmoothedPos : c.TargetPos);
            Vector3 rightLocal = hasRight
                ? new Vector3(target2D.x, target2D.y, -0.07f / avgScale)
                : new Vector3(0.10f / avgScale, -0.04f / avgScale, -0.08f / avgScale);
            Vector3 leftLocal = new Vector3(-0.20f / avgScale, -0.08f / avgScale, -0.04f / avgScale);
            Vector3 lookLocal = hasRight ? new Vector3(target2D.x, target2D.y, 0f) : Vector3.zero;

            rightHandWorld = ChartLocalToTableWorld(map, rightLocal);
            leftHandWorld = ChartLocalToTableWorld(map, leftLocal);
            lookWorld = ChartLocalToTableWorld(map, lookLocal);
            if ((lookWorld - avatarWorldPos).sqrMagnitude > 2.6f * 2.6f)
                return false;
            return true;
        }

        private void SampleLocalCursor()
        {
            var camUi = MapTableCamera.instance;
            var mapItem = camUi != null ? camUi.currentMap as ShipItemFoldable : null;
            MapChart chart = mapItem != null ? mapItem.mapChart : null;
            if (mapItem == null || chart == null || ItemSync.Instance == null ||
                !ItemSync.Instance.TrySharedIdentity(mapItem, out int mapId, out int prefab))
            {
                if (_localCursorActive) SendCursorOff();
                return;
            }

            Bind(chart);
            byte flags = ChartCursorMsg.Active;
            if (camUi.currentLineColor > 0) flags |= ChartCursorMsg.ToolQuill;
            else if (MapProtActiveRef != null ? MapProtActiveRef(camUi) : (MapProtActiveField != null && (bool)MapProtActiveField.GetValue(camUi))) flags |= ChartCursorMsg.ToolProtractor;

            Vector2 pos = _lastCursorPos;
            if (TryRaycastLocalChart(camUi, chart, out Vector2 hitPos))
            {
                flags |= ChartCursorMsg.OnPaper;
                pos = hitPos;
            }

            Vector2 start = Vector2.zero;
            bool drawing = ChartDrawingLineRef != null
                ? ChartDrawingLineRef(chart)
                : (ChartDrawingLineField != null && (bool)ChartDrawingLineField.GetValue(chart));
            ChartLine line = ChartCurrentLineRef != null
                ? ChartCurrentLineRef(chart)
                : (ChartCurrentLineField != null ? ChartCurrentLineField.GetValue(chart) as ChartLine : null);
            if (drawing && line != null && line.color > 0)
            {
                flags |= ChartCursorMsg.DrawingPreview;
                start = new Vector2(Mathf.Clamp(line.startX, -2f, 2f), Mathf.Clamp(line.startY, -2f, 2f));
            }
            int activeColor = drawing && line != null && line.color > 0 ? line.color : camUi.currentLineColor;
            int packedColor = Mathf.Clamp(activeColor, 0, 7);
            flags |= (byte)((packedColor << FlagColorShift) & FlagColorMask);

            float now = Time.unscaledTime;
            bool becameActive = !_localCursorActive || _localCursorMapId != mapId;
            bool toolChanged = (_lastCursorFlags & (ChartCursorMsg.ToolQuill | ChartCursorMsg.ToolProtractor | ChartCursorMsg.DrawingPreview | ChartCursorMsg.OnPaper | FlagColorMask)) !=
                               (flags & (ChartCursorMsg.ToolQuill | ChartCursorMsg.ToolProtractor | ChartCursorMsg.DrawingPreview | ChartCursorMsg.OnPaper | FlagColorMask));
            bool moved = (flags & ChartCursorMsg.OnPaper) != 0 && (pos - _lastCursorPos).sqrMagnitude > 0.0015f * 0.0015f;
            bool keepalive = now - _lastCursorSendAt >= 1.0f;

            if (!becameActive && !toolChanged && !keepalive && (!moved || now < _cursorRetrySendAt))
                return;

            _localCursorActive = true;
            _localCursorMapId = mapId;
            _localCursorPrefab = prefab;
            _lastCursorFlags = flags;
            _lastCursorPos = pos;
            _lastCursorStart = start;
            _lastCursorSendAt = now;
            _cursorRetrySendAt = now + 0.033f;

            var msg = new ChartCursorMsg
            {
                ActorNetId = SessionGateway.LocalNetId(),
                InstanceId = mapId,
                PrefabIndex = prefab,
                Flags = flags,
                X = pos.x,
                Y = pos.y,
                StartX = start.x,
                StartY = start.y,
            };
            SendChartCursor(msg, becameActive || toolChanged ? DeliveryMethod.ReliableOrdered : DeliveryMethod.Unreliable);
        }

        private void SendChartCursor(ChartCursorMsg msg, DeliveryMethod method)
        {
            if (DeckMode) {
                if (!_documents.TryGetValue(msg.InstanceId,out var doc) || !LocalDeck(doc,out var basis) || doc.Deck?.Accepted==null || !LocalWitness(basis,doc.Deck.Accepted))return;
                msg.DeckScope=doc.Deck.Accepted;
            }
            SessionGateway.Send(msg,method);
        }
        private void SendCursorOff()
        {
            _localCursorActive = false;
            SendChartCursor(new ChartCursorMsg
            {
                ActorNetId = SessionGateway.LocalNetId(),
                InstanceId = _localCursorMapId,
                PrefabIndex = _localCursorPrefab,
                Flags = 0,
            }, DeliveryMethod.ReliableOrdered);
            _localCursorMapId = 0;
            _localCursorPrefab = 0;
            _lastCursorFlags = 0;
        }

        private static bool TryRaycastLocalChart(MapTableCamera camUi, MapChart chart, out Vector2 localPos)
        {
            localPos = Vector2.zero;
            if (camUi == null || camUi.cam == null || chart == null) return false;
            try
            {
                bool trackMouse = MapTrackMouseRef != null
                    ? MapTrackMouseRef(camUi)
                    : (MapTrackMouseField == null || (bool)MapTrackMouseField.GetValue(camUi));
                Ray ray = !trackMouse && camUi.controllerPointer != null
                    ? camUi.cam.ScreenPointToRay(camUi.cam.WorldToScreenPoint(camUi.controllerPointer.position))
                    : camUi.cam.ScreenPointToRay(Input.mousePosition);
                if (Physics.Raycast(ray, out RaycastHit hit, 160f, 8388608))
                {
                    var hitChart = hit.collider != null ? hit.collider.GetComponent<MapChart>() : null;
                    if (ReferenceEquals(hitChart, chart))
                    {
                        Vector3 lp = hit.collider.transform.InverseTransformPoint(hit.point);
                        localPos = new Vector2(Mathf.Clamp(lp.x, -2f, 2f), Mathf.Clamp(lp.y, -2f, 2f));
                        return true;
                    }
                }
            }
            catch { }
            return false;
        }

        private void UpdateRemoteCursors(float unscaledDt)
        {
            if (_cursors.Count == 0) return;
            float now = Time.unscaledTime;
            var openMap = MapTableCamera.instance != null ? MapTableCamera.instance.currentMap as ShipItemFoldable : null;

            List<uint> expired = null;
            foreach (var kv in _cursors)
            {
                var c = kv.Value;
                if ((c.Flags & ChartCursorMsg.Active) == 0 || now - c.UpdatedAt > 2.5f)
                {
                    (expired ?? (expired = new List<uint>())).Add(kv.Key);
                    continue;
                }

                var doc = ResolveDocument(c.MapId);
                if (DeckMode && (!LocalDeck(doc,out var live) || doc.Deck?.Accepted==null || !LocalWitness(live,doc.Deck.Accepted))) { (expired ?? (expired=new List<uint>())).Add(kv.Key); continue; }
                var map = doc?.Map;
                var mapRoot = MapRootOf(map);
                bool showPaper = map != null && mapRoot != null && mapRoot.amount < 1f &&
                                 map.gameObject.activeInHierarchy &&
                                 (c.Flags & ChartCursorMsg.OnPaper) != 0 &&
                                 (openMap == null || ReferenceEquals(openMap, mapRoot));
                if (!showPaper)
                {
                    if (c.StylusGo != null && c.StylusGo.activeSelf) c.StylusGo.SetActive(false);
                    if (c.ProtractorGo != null && c.ProtractorGo.activeSelf) c.ProtractorGo.SetActive(false);
                    if (c.PreviewGo != null && c.PreviewGo.activeSelf) c.PreviewGo.SetActive(false);
                    continue;
                }

                Vector2 cursorPos = EvaluateBufferedCursor(kv.Key, c, out Vector2 evalPos, out Vector2 evalStart)
                    ? evalPos
                    : c.TargetPos;
                c.SmoothedPos = cursorPos;
                c.StartPos = evalStart;
                c.HasSmoothed = true;

                EnsureCursorVisuals(c, map);
                int layer = openMap != null
                    ? map.gameObject.layer
                    : (map.chartRenderer != null ? map.chartRenderer.gameObject.layer : 0);
                float avgScale = AvgChartScale(map.transform);
                bool isQuill = (c.Flags & ChartCursorMsg.ToolQuill) != 0;
                bool isProtractor = (c.Flags & ChartCursorMsg.ToolProtractor) != 0;
                int colorIndex = (c.Flags & FlagColorMask) >> FlagColorShift;
                Color pencilColor = ResolvePreviewColor(colorIndex);

                if (c.StylusGo != null)
                {
                    if (!isProtractor)
                    {
                        if (c.StylusGo.transform.parent != map.transform)
                            c.StylusGo.transform.SetParent(map.transform, false);
                        c.StylusGo.layer = layer;
                        for (int i = 0; i < c.StylusGo.transform.childCount; i++)
                            c.StylusGo.transform.GetChild(i).gameObject.layer = layer;
                        c.StylusGo.transform.localPosition = new Vector3(c.SmoothedPos.x, c.SmoothedPos.y, -0.003f / avgScale);
                        c.StylusGo.transform.localRotation = Quaternion.Euler(-62f, 0f, 22f);
                        c.StylusGo.transform.localScale = Vector3.one / avgScale;
                        if (c.StylusRenderer != null)
                        {
                            Material mat = GetStylusMaterial(isQuill);
                            if (mat != null && !ReferenceEquals(c.StylusRenderer.sharedMaterial, mat))
                                c.StylusRenderer.sharedMaterial = mat;
                        }
                        if (!c.StylusGo.activeSelf) c.StylusGo.SetActive(true);
                    }
                    else if (c.StylusGo.activeSelf)
                    {
                        c.StylusGo.SetActive(false);
                    }
                }

                if (c.ProtractorGo != null)
                {
                    if (isProtractor)
                    {
                        if (c.ProtractorGo.transform.parent != map.transform)
                            c.ProtractorGo.transform.SetParent(map.transform, false);
                        c.ProtractorGo.layer = layer;
                        for (int i = 0; i < c.ProtractorGo.transform.childCount; i++)
                            c.ProtractorGo.transform.GetChild(i).gameObject.layer = layer;
                        c.ProtractorGo.transform.localPosition = new Vector3(c.SmoothedPos.x, c.SmoothedPos.y, -0.0025f / avgScale);
                        c.ProtractorGo.transform.localRotation = Quaternion.identity;
                        c.ProtractorGo.transform.localScale = Vector3.one / avgScale;
                        if (!c.ProtractorGo.activeSelf) c.ProtractorGo.SetActive(true);
                    }
                    else if (c.ProtractorGo.activeSelf)
                    {
                        c.ProtractorGo.SetActive(false);
                    }
                }

                bool showPreview = (c.Flags & ChartCursorMsg.DrawingPreview) != 0 && colorIndex > 0;
                if (c.PreviewGo != null && c.PreviewLine != null)
                {
                    if (showPreview)
                    {
                        if (c.PreviewGo.transform.parent != map.transform)
                            c.PreviewGo.transform.SetParent(map.transform, false);
                        c.PreviewGo.layer = layer;
                        c.PreviewGo.transform.localPosition = new Vector3(0f, 0f, -0.002f / avgScale);
                        c.PreviewGo.transform.localRotation = Quaternion.identity;
                        c.PreviewGo.transform.localScale = Vector3.one;
                        c.PreviewLine.widthMultiplier = colorIndex == 0 ? 0.004f : 0.005f;
                        c.PreviewLine.startColor = pencilColor;
                        c.PreviewLine.endColor = pencilColor;
                        c.PreviewLine.SetPosition(0, new Vector3(c.StartPos.x, c.StartPos.y, 0f));
                        c.PreviewLine.SetPosition(1, new Vector3(c.SmoothedPos.x, c.SmoothedPos.y, 0f));
                        if (!c.PreviewGo.activeSelf) c.PreviewGo.SetActive(true);
                    }
                    else if (c.PreviewGo.activeSelf)
                    {
                        c.PreviewGo.SetActive(false);
                    }
                }
            }

            if (expired != null)
            {
                for (int i = 0; i < expired.Count; i++)
                    RemoveActor(expired[i]);
            }
        }

        private Document ResolveDocument(int mapId)
        {
            if (mapId == 0) return null;
            if (_documents.TryGetValue(mapId, out var doc)) return doc;
            if (ItemSync.Instance == null) return null;
            ItemSync.Instance.CollectSharedMaps(_mapScratch);
            for (int i = 0; i < _mapScratch.Count; i++)
            {
                var bound = Bind(_mapScratch[i]);
                if (bound != null && bound.Id == mapId)
                {
                    _mapScratch.Clear();
                    return bound;
                }
            }
            _mapScratch.Clear();
            return null;
        }

        private static ShipItemFoldable MapRootOf(MapChart chart)
        {
            if (chart == null) return null;
            try
            {
                var orig = ChartOriginalParentRef != null
                    ? ChartOriginalParentRef(chart)
                    : (ChartOriginalParentField != null ? ChartOriginalParentField.GetValue(chart) as Transform : null);
                if (orig != null) return orig.GetComponent<ShipItemFoldable>();
            }
            catch { }
            return chart.GetComponentInParent<ShipItemFoldable>();
        }

        private static Vector3 ChartLocalToTableWorld(MapChart chart, Vector3 chartLocal)
        {
            try
            {
                var origParent = ChartOriginalParentRef != null
                    ? ChartOriginalParentRef(chart)
                    : (ChartOriginalParentField != null ? ChartOriginalParentField.GetValue(chart) as Transform : null);
                if (origParent != null && MapTableCamera.instance != null && MapTableCamera.instance.currentMap != null)
                {
                    Vector3 pos = ChartOriginalLocalPosRef != null
                        ? ChartOriginalLocalPosRef(chart)
                        : (ChartOriginalLocalPosField != null ? (Vector3)ChartOriginalLocalPosField.GetValue(chart) : Vector3.zero);
                    Quaternion rot = ChartOriginalLocalRotRef != null
                        ? ChartOriginalLocalRotRef(chart)
                        : (ChartOriginalLocalRotField != null ? (Quaternion)ChartOriginalLocalRotField.GetValue(chart) : Quaternion.identity);
                    Vector3 scaled = Vector3.Scale(chartLocal, chart.transform.lossyScale);
                    return origParent.TransformPoint(pos) + (origParent.rotation * rot) * scaled;
                }
            }
            catch { }
            return chart.transform.TransformPoint(chartLocal);
        }

        private static float AvgChartScale(Transform t)
        {
            if (t == null) return 1f;
            Vector3 s = t.lossyScale;
            return Mathf.Clamp((Mathf.Abs(s.x) + Mathf.Abs(s.y) + Mathf.Abs(s.z)) / 3f, 0.05f, 20f);
        }

        private static Material GetCursorMaterial()
        {
            if (_sharedCursorMat != null) return _sharedCursorMat;
            Shader sh = Shader.Find("Sprites/Default");
            if (sh == null) return null;
            _sharedCursorMat = new Material(sh) { color = Color.white };
            return _sharedCursorMat;
        }

        private static Material GetStylusMaterial(bool isQuill)
        {
            ref Material slot = ref (isQuill ? ref _sharedQuillMat : ref _sharedStylusMat);
            if (slot != null) return slot;
            Shader sh = Shader.Find("Sprites/Default");
            if (sh == null) return null;
            slot = new Material(sh)
            {
                color = isQuill ? new Color(0.88f, 0.25f, 0.20f, 0.95f) : new Color(0.90f, 0.72f, 0.28f, 0.95f)
            };
            return slot;
        }

        private static Color ResolvePreviewColor(int colorIndex)
        {
            if (colorIndex == 0)
                return new Color(0.92f, 0.78f, 0.36f, 0.80f);
            var texRenderer = MapChartTextureRenderer.instance;
            Material[] mats = texRenderer != null ? texRenderer.lineColors : null;
            if (mats != null && colorIndex > 0 && colorIndex < mats.Length && mats[colorIndex] != null)
            {
                Color c = mats[colorIndex].color;
                c.a = 0.85f;
                return c;
            }
            switch (colorIndex)
            {
                case 1: return new Color(0.16f, 0.16f, 0.18f, 0.85f);
                case 2: return new Color(0.84f, 0.22f, 0.18f, 0.85f);
                case 3: return new Color(0.18f, 0.45f, 0.82f, 0.85f);
                case 4: return new Color(0.20f, 0.65f, 0.30f, 0.85f);
                default: return new Color(0.88f, 0.22f, 0.18f, 0.80f);
            }
        }

        private static Material GetProtractorMaterial()
        {
            if (_sharedProtractorMat != null) return _sharedProtractorMat;
            Shader sh = Shader.Find("Sprites/Default");
            if (sh == null) return null;
            _sharedProtractorMat = new Material(sh)
            {
                color = new Color(0.88f, 0.74f, 0.34f, 0.85f)
            };
            return _sharedProtractorMat;
        }

        private static void EnsureCursorVisuals(RemoteCursor c, MapChart chart)
        {
            if (c.StylusGo == null)
            {
                var root = new GameObject("CoopChartStylus");
                root.transform.SetParent(chart.transform, false);
                var shaft = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
                shaft.name = "Shaft";
                var col = shaft.GetComponent<Collider>();
                if (col != null)
                {
                    col.enabled = false;
                    UnityEngine.Object.Destroy(col);
                }
                shaft.transform.SetParent(root.transform, false);
                shaft.transform.localPosition = new Vector3(0f, 0.045f, 0f);
                shaft.transform.localScale = new Vector3(0.008f, 0.045f, 0.008f);
                var rend = shaft.GetComponent<Renderer>();
                if (rend != null)
                {
                    Material mat = GetStylusMaterial(false);
                    if (mat != null) rend.sharedMaterial = mat;
                    rend.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                    rend.receiveShadows = false;
                }
                c.StylusGo = root;
                c.StylusRenderer = rend;
            }

            if (c.ProtractorGo == null)
            {
                var pgo = new GameObject("CoopChartProtractor");
                pgo.transform.SetParent(chart.transform, false);
                var ring = pgo.AddComponent<LineRenderer>();
                ring.useWorldSpace = false;
                ring.loop = true;
                const int segments = 32;
                ring.positionCount = segments;
                ring.widthMultiplier = 0.004f;
                const float r = 0.055f;
                for (int i = 0; i < segments; i++)
                {
                    float ang = i * (Mathf.PI * 2f / segments);
                    ring.SetPosition(i, new Vector3(Mathf.Cos(ang) * r, Mathf.Sin(ang) * r, 0f));
                }
                Material pmat = GetProtractorMaterial();
                if (pmat != null) ring.sharedMaterial = pmat;
                ring.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                ring.receiveShadows = false;

                var crossGo = new GameObject("Cross");
                crossGo.transform.SetParent(pgo.transform, false);
                var cross = crossGo.AddComponent<LineRenderer>();
                cross.useWorldSpace = false;
                cross.positionCount = 5;
                cross.widthMultiplier = 0.0025f;
                cross.SetPosition(0, new Vector3(-r, 0f, 0f));
                cross.SetPosition(1, new Vector3(r, 0f, 0f));
                cross.SetPosition(2, Vector3.zero);
                cross.SetPosition(3, new Vector3(0f, -r, 0f));
                cross.SetPosition(4, new Vector3(0f, r, 0f));
                if (pmat != null) cross.sharedMaterial = pmat;
                cross.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                cross.receiveShadows = false;

                pgo.SetActive(false);
                c.ProtractorGo = pgo;
            }

            if (c.PreviewGo == null)
            {
                var pgo = new GameObject("CoopChartPreviewLine");
                pgo.transform.SetParent(chart.transform, false);
                var lr = pgo.AddComponent<LineRenderer>();
                lr.useWorldSpace = false;
                lr.positionCount = 2;
                lr.widthMultiplier = 0.005f;
                Material mat = GetCursorMaterial();
                if (mat != null) lr.sharedMaterial = mat;
                lr.startColor = new Color(0.88f, 0.22f, 0.18f, 0.75f);
                lr.endColor = new Color(0.88f, 0.22f, 0.18f, 0.75f);
                lr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                lr.receiveShadows = false;
                pgo.SetActive(false);
                c.PreviewGo = pgo;
                c.PreviewLine = lr;
            }
        }

        private void ClearAllCursors()
        {
            foreach (var c in _cursors.Values)
                DestroyCursorVisuals(c);
            _cursors.Clear();
        }

        private static void DestroyCursorVisuals(RemoteCursor c)
        {
            if (c == null) return;
            if (c.StylusGo != null)
            {
                try { UnityEngine.Object.Destroy(c.StylusGo); } catch { }
                c.StylusGo = null;
            }
            if (c.ProtractorGo != null)
            {
                try { UnityEngine.Object.Destroy(c.ProtractorGo); } catch { }
                c.ProtractorGo = null;
            }
            if (c.PreviewGo != null)
            {
                try { UnityEngine.Object.Destroy(c.PreviewGo); } catch { }
                c.PreviewGo = null;
            }
            c.PreviewLine = null;
            c.StylusRenderer = null;
        }
    }
    internal static class ChartPatches
    {
        internal static bool DeckEditReady { get; private set; }
        internal static void Apply(Harmony harmony)
        {
            var hooks = new PatchHookCatalog();
            hooks.Install(typeof(MapChart), "OnActivate", new[] { typeof(Vector3) }, method => harmony.Patch(method,
                prefix: Callback(nameof(PreEdit)), postfix: Callback(nameof(PostEdit))));
            DeckEditReady = hooks.Installed == 1 && hooks.Ready == hooks.Total;
            PatchHealth.Report("Charts", hooks);
        }
        private static HarmonyMethod Callback(string name) => new HarmonyMethod(typeof(ChartPatches).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic));
        private static void Report(Exception error) { try { Plugin.Logger?.LogWarning("[ChartPatches] " + error); } catch { } }
        private static bool PreEdit(MapChart __instance, out Dictionary<object, ChartMark> __state)
        {
            Dictionary<object, ChartMark> state = null;
            bool allowed=true;
            PatchGuard.Run(() => { if (!InteractionContext.Suppressed) { allowed=ChartSync.Instance?.Prepare(__instance)!=false; if(allowed) state=ChartSync.Capture(__instance); } }, Report); __state=state; return allowed;
        }
        private static void PostEdit(MapChart __instance, Dictionary<object, ChartMark> __state)
            => PatchGuard.Run(() => { if (__state != null && !InteractionContext.Suppressed) ChartSync.Instance?.NotifyChanged(__instance, __state); }, Report);
    }
}
