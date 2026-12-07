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
    public sealed class ChartSync
    {
        public static ChartSync Instance { get; private set; }
        private readonly CoopNet _net;
        private sealed class Document
        {
            internal MapChart Map;
            internal int Id, Prefab;
            internal uint Revision = 1, DrawOrder;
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

        private sealed class RemoteCursor
        {
            internal int MapId, Prefab;
            internal byte Flags;
            internal Vector2 TargetPos, SmoothedPos, StartPos;
            internal bool HasSmoothed;
            internal float UpdatedAt;
            internal GameObject StylusGo;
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

        private bool _localCursorActive;
        private int _localCursorMapId;
        private int _localCursorPrefab;
        private byte _lastCursorFlags;
        private Vector2 _lastCursorPos;
        private Vector2 _lastCursorStart;
        private float _lastCursorSendAt;
        private float _cursorRetrySendAt;
        public string LastAction { get; private set; } = "—";
        private bool IsConnectedSession => SessionGateway.IsGameplayConnected(_net);

        public ChartSync(CoopNet net) { _net = net; Instance = this; }
        internal void Prepare(MapChart map) { if (IsConnectedSession) Bind(map); }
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
                return cached;
            Transform origParent = ChartOriginalParentRef != null
                ? ChartOriginalParentRef(map)
                : (ChartOriginalParentField != null ? ChartOriginalParentField.GetValue(map) as Transform : ItemComponents.Read<Transform>(map, "originalParent"));
            var root = origParent != null ? origParent.GetComponent<ShipItem>() : map.GetComponentInParent<ShipItem>();
            int id, prefab;
            if (root == null || ItemSync.Instance == null || !ItemSync.Instance.TrySharedIdentity(root, out id, out prefab)) return null;
            if (_documents.TryGetValue(id, out var existing)) { existing.Map = map; _byMap[map] = existing; return existing; }
            var doc = new Document { Map = map, Id = id, Prefab = prefab };
            var initial = _waitingInput.TryGetValue(map, out var waiting) ? waiting : Capture(map);
            foreach (var pair in initial)
            {
                var mark = pair.Value; mark.Id = ++doc.DrawOrder; mark.Order = doc.DrawOrder;
                doc.Ids[pair.Key] = mark.Id; doc.Marks[mark.Id] = mark;
            }
            _documents[id] = doc;
            _byMap[map] = doc;
            if (SessionGateway.IsBubbleLeader(_net)) Send(doc, null);
            else if (SessionGateway.IsBubbleMember(_net))
                SessionGateway.Send(_net, new ChartRequestMsg { InstanceId = id, PrefabIndex = prefab, Action = ChartAction.Baseline }, DeliveryMethod.ReliableOrdered);
            return doc;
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
                if (_waitingInput.TryGetValue(map, out var before)) { _waitingInput.Remove(map); NotifyChanged(map, before); }
                if (_incoming.TryGetValue(doc.Id, out var incoming) && incoming.Ready != null)
                { Apply(doc, incoming.Header, incoming.Ready); _incoming.Remove(doc.Id); }
            }
            _mapScratch.Clear();
        }
        private ulong NewMark()
        { if (++_nextMark == 0) ++_nextMark; return ((ulong)SessionGateway.LocalNetId(_net) << 32) | _nextMark; }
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
                LastAction = "out chart map=" + doc.Id;
                PlayerActionSoundSync.Instance?.NotifyLocal(PlayerSoundKind.ChartWrite);
            }
        }
        private void Submit(Document doc, ChartAction action, ChartMark mark)
        {
            if (SessionGateway.IsBubbleLeader(_net))
            { Update(doc, action, mark); Send(doc, null); return; }
            if (!SessionGateway.IsBubbleMember(_net)) return;
            if (++_nextRequest == 0) ++_nextRequest; doc.Gate.Begin(_nextRequest);
            SessionGateway.Send(_net, new ChartRequestMsg { InstanceId = doc.Id, PrefabIndex = doc.Prefab, RequestId = _nextRequest, Action = action, Mark = mark }, DeliveryMethod.ReliableOrdered);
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
            if (!SessionGateway.IsBubbleLeader(_net)) return;
            uint actor = SessionGateway.SenderNetId(_net, peer); if (actor == 0) return;
            var item = ItemSync.Instance.HostFindItem(msg.InstanceId, msg.PrefabIndex) as ShipItemFoldable;
            var doc = item != null ? Bind(item.mapChart) : null;
            if (doc == null)
            { SessionGateway.Send(_net, peer, new ChartStateMsg { InstanceId = msg.InstanceId, PrefabIndex = msg.PrefabIndex, Requester = actor, RequestId = msg.RequestId, Missing = true }, DeliveryMethod.ReliableOrdered); return; }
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
                if (peer == null) SessionGateway.Send(_net, msg, DeliveryMethod.ReliableOrdered); else SessionGateway.Send(_net, peer, msg, DeliveryMethod.ReliableOrdered);
            }
        }
        public void OnState(ChartStateMsg msg, NetPeer peer)
        {
            if (!SessionGateway.IsBubbleMember(_net) || !SessionGateway.IsFromServerOrHost(_net, peer)) return;
            uint myNetId = SessionGateway.LocalNetId(_net);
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
            uint myNetId = SessionGateway.LocalNetId(_net);
            if (msg.Missing)
            {
                // Clear the matching technical failure without inventing replacement chart contents.
                doc.Gate.Cancel(msg.Requester, msg.RequestId, myNetId);
                Plugin.Logger.LogWarning("[ChartSync] Missing host map id=" + msg.InstanceId + " request=" + msg.RequestId); return;
            }
            if (!doc.Gate.Receive(msg.Revision, msg.Revision, msg.Requester, msg.RequestId, myNetId, out var changed, out var pose)) return;
            doc.Revision = msg.Revision; doc.Marks.Clear(); foreach (var mark in marks) doc.Marks[mark.Id] = mark;
            Replace(doc, marks);
        }
        private static void Replace(Document doc, ChartMark[] marks)
        {
            var chart = doc.Map.chartData;
            var current = Capture(doc.Map).Values.ToArray(); bool visualChanged = current.Length != marks.Length;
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
                ? ChartCurrentLineRef(doc.Map)
                : (ChartCurrentLineField != null ? ChartCurrentLineField.GetValue(doc.Map) as ChartLine : ItemComponents.Read<ChartLine>(doc.Map, "currentLine"));
            if (currentLine == null) chart.tempLine = null;
            if (visualChanged && doc.Map.chartRenderer?.material.mainTexture is RenderTexture)
            {
                doc.Map.UpdateTexture();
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

        public void OnCursor(ChartCursorMsg msg, NetPeer peer)
        {
            if (msg == null || !IsConnectedSession) return;
            if (SessionGateway.IsP2PHost(_net))
            {
                uint actor = _net.PlayerNetIdForPeer(peer);
                if (actor == 0) return;
                msg.ActorNetId = actor;
                DeliveryMethod relayMode = (msg.Flags & ChartCursorMsg.Active) == 0
                    ? DeliveryMethod.ReliableOrdered
                    : DeliveryMethod.Unreliable;
                _net.RelayExcept(msg, peer, relayMode);
            }
            else if (!SessionGateway.IsFromServerOrHost(_net, peer))
            {
                return;
            }

            if (msg.ActorNetId == 0 || msg.ActorNetId == SessionGateway.LocalNetId(_net)) return;
            if ((msg.Flags & ChartCursorMsg.Active) == 0)
            {
                RemoveActor(msg.ActorNetId);
                return;
            }

            if (!_cursors.TryGetValue(msg.ActorNetId, out var cursor))
                _cursors[msg.ActorNetId] = cursor = new RemoteCursor();

            cursor.MapId = msg.InstanceId;
            cursor.Prefab = msg.PrefabIndex;
            cursor.Flags = msg.Flags;
            if ((msg.Flags & ChartCursorMsg.OnPaper) != 0)
            {
                cursor.TargetPos = new Vector2(Mathf.Clamp(msg.X, -2f, 2f), Mathf.Clamp(msg.Y, -2f, 2f));
                if (!cursor.HasSmoothed)
                {
                    cursor.SmoothedPos = cursor.TargetPos;
                    cursor.HasSmoothed = true;
                }
            }
            else
            {
                cursor.HasSmoothed = false;
            }
            if ((msg.Flags & ChartCursorMsg.DrawingPreview) != 0)
                cursor.StartPos = new Vector2(Mathf.Clamp(msg.StartX, -2f, 2f), Mathf.Clamp(msg.StartY, -2f, 2f));
            cursor.UpdatedAt = Time.unscaledTime;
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
            Vector2 target2D = c.HasSmoothed ? c.SmoothedPos : c.TargetPos;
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

            float now = Time.unscaledTime;
            bool becameActive = !_localCursorActive || _localCursorMapId != mapId;
            bool toolChanged = (_lastCursorFlags & (ChartCursorMsg.ToolQuill | ChartCursorMsg.ToolProtractor | ChartCursorMsg.DrawingPreview | ChartCursorMsg.OnPaper)) !=
                               (flags & (ChartCursorMsg.ToolQuill | ChartCursorMsg.ToolProtractor | ChartCursorMsg.DrawingPreview | ChartCursorMsg.OnPaper));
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
            _cursorRetrySendAt = now + 0.085f;

            var msg = new ChartCursorMsg
            {
                ActorNetId = SessionGateway.LocalNetId(_net),
                InstanceId = mapId,
                PrefabIndex = prefab,
                Flags = flags,
                X = pos.x,
                Y = pos.y,
                StartX = start.x,
                StartY = start.y,
            };
            SessionGateway.Send(_net, msg, becameActive || toolChanged ? DeliveryMethod.ReliableOrdered : DeliveryMethod.Unreliable);
        }

        private void SendCursorOff()
        {
            _localCursorActive = false;
            SessionGateway.Send(_net, new ChartCursorMsg
            {
                ActorNetId = SessionGateway.LocalNetId(_net),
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
            float blend = 1f - Mathf.Exp(-18f * Mathf.Max(unscaledDt, 1e-4f));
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
                var map = doc?.Map;
                var mapRoot = MapRootOf(map);
                bool showPaper = map != null && mapRoot != null && mapRoot.amount < 1f &&
                                 map.gameObject.activeInHierarchy &&
                                 (c.Flags & ChartCursorMsg.OnPaper) != 0 &&
                                 (openMap == null || ReferenceEquals(openMap, mapRoot));
                if (!showPaper)
                {
                    if (c.StylusGo != null && c.StylusGo.activeSelf) c.StylusGo.SetActive(false);
                    if (c.PreviewGo != null && c.PreviewGo.activeSelf) c.PreviewGo.SetActive(false);
                    continue;
                }

                c.SmoothedPos = c.HasSmoothed ? Vector2.Lerp(c.SmoothedPos, c.TargetPos, blend) : c.TargetPos;
                c.HasSmoothed = true;

                EnsureCursorVisuals(c, map);
                int layer = openMap != null
                    ? map.gameObject.layer
                    : (map.chartRenderer != null ? map.chartRenderer.gameObject.layer : 0);
                float avgScale = AvgChartScale(map.transform);

                if (c.StylusGo != null)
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
                        bool isQuill = (c.Flags & ChartCursorMsg.ToolQuill) != 0;
                        Material mat = GetStylusMaterial(isQuill);
                        if (mat != null && !ReferenceEquals(c.StylusRenderer.sharedMaterial, mat))
                            c.StylusRenderer.sharedMaterial = mat;
                    }
                    if (!c.StylusGo.activeSelf) c.StylusGo.SetActive(true);
                }

                bool showPreview = (c.Flags & ChartCursorMsg.DrawingPreview) != 0;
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
                        c.PreviewLine.widthMultiplier = 0.005f;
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
        internal static void Apply(Harmony harmony)
        {
            var hooks = new PatchHookCatalog();
            hooks.Install(typeof(MapChart), "OnActivate", new[] { typeof(Vector3) }, method => harmony.Patch(method,
                prefix: Callback(nameof(PreEdit)), postfix: Callback(nameof(PostEdit))));
            PatchHealth.Report("Charts", hooks);
        }
        private static HarmonyMethod Callback(string name) => new HarmonyMethod(typeof(ChartPatches).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic));
        private static void Report(Exception error) { try { Plugin.Logger?.LogWarning("[ChartPatches] " + error); } catch { } }
        private static void PreEdit(MapChart __instance, out Dictionary<object, ChartMark> __state)
        {
            Dictionary<object, ChartMark> state = null;
            PatchGuard.Run(() => { if (!InteractionContext.Suppressed) { ChartSync.Instance?.Prepare(__instance); state = ChartSync.Capture(__instance); } }, Report); __state = state;
        }
        private static void PostEdit(MapChart __instance, Dictionary<object, ChartMark> __state)
            => PatchGuard.Run(() => { if (__state != null && !InteractionContext.Suppressed) ChartSync.Instance?.NotifyChanged(__instance, __state); }, Report);
    }
}
