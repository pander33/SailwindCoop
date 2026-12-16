using System;
using System.Collections.Generic;
using LiteNetLib;
using LiteNetLib.Utils;
using System.Reflection;
using HarmonyLib;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// AI-корабли (<c>NPCBoatController</c>) — host-authoritative, как и лодка игрока.
    ///
    /// Раньше их не синхронизировали вовсе, и у каждой машины ходил свой флот: гость видел пустое
    /// море там, где хост встречал торговца. Теперь пары «поза + входы ИИ» едут снапшотами, а клиент
    /// ведёт корпус через <see cref="NetTransform"/>.
    ///
    /// Три решения, которые стоит понимать, прежде чем это править:
    ///
    /// 1. **Появления не передаются.** NPC-лодки — фиксированные объекты сцены, не рантайм-спавн;
    ///    подробности и идентификатор — в <see cref="NpcBoatLocator"/>.
    ///
    /// 2. **Паруса не передаются.** Их крутит <c>NPCBoatController.Update</c> из трёх полей ИИ, и мы
    ///    синхронизируем эти входы, оставляя расчёт локальной симуляции клиента — иначе вместо
    ///    плавного набора парусов будут ступеньки с частотой снапшотов. Тот же приём, что в
    ///    <see cref="CrestWaterSync"/>.
    ///
    /// 3. **Радиус активации — часть фичи, а не оптимизация.** <c>BoatHorizon.DistanceCheck</c>
    ///    считает расстояние до ЛОКАЛЬНОГО игрока, а <c>NPCBoatController.FixedUpdate</c> и
    ///    <c>Update</c> целиком выходят при <c>!closeToPlayer</c>. ИИ живёт только у хоста, поэтому
    ///    корабль, далёкий от хоста, но близкий к гостю, у хоста заморожен — и гость смотрит на
    ///    статую, сколько бы снапшотов ни ходило. Расширяет радиус <see cref="NpcBoatPatches"/>.
    /// </summary>
    public sealed class NpcBoatSync
    {
        public static NpcBoatSync Instance { get; private set; }

        private readonly CoopNet _net;

        /// <summary>Частота снапшотов. Корабли ИИ тихоходны, 5 Гц с интерполяцией хватает.</summary>
        public float SendHz = 5f;

        /// <summary>Пороги отправки: ниже них движение неразличимо, а канал занимать незачем.</summary>
        private const float PosEpsilon = 0.1f;
        private const float RotEpsilonDeg = 1f;
        private const float UrgentRadiusSq = 1500f * 1500f;
        private const int MaxUrgentBatches = 3;
        private const int BaselineBatchesPerTick = 3;
        private readonly Dictionary<NetPeer, int> _pendingClassicBaselines = new Dictionary<NetPeer, int>();
        private readonly List<NetPeer> _classicBaselineKeys = new List<NetPeer>();
        private readonly NetDataWriter _npcBody = new NetDataWriter();
        private int _urgentCursor, _dedicatedBaselineCursor = -1;
        private const int MaxKeepalivePerTick = 8;

        /// <summary>Даже неподвижный корабль подтверждает себя раз в секунду — чтобы поздно вошедший
        /// клиент получил его позу, не дожидаясь, пока тот тронется.</summary>
        private const float KeepaliveSec = 1f;

        private float _sendStamp = float.NegativeInfinity;
        private int _rotateStart;   // с какого индекса начинать обход спящих лодок, чтобы никто не голодал

        private sealed class HostEntry
        {
            public NPCBoatController Controller;
            public Rigidbody Rb;
            public BoatHorizon Horizon;
            public Vector3 Pos;
            public Quaternion Rot;
            public int Target = int.MinValue;
            public int Dock = int.MinValue;
            public float Stamp = float.NegativeInfinity;
        }

        private readonly Dictionary<int, HostEntry> _sent = new Dictionary<int, HostEntry>();
        private readonly List<NpcBoatStateMsg.Entry> _batch =
            new List<NpcBoatStateMsg.Entry>(NpcBoatStateMsg.MaxPerPacket);
        private readonly List<NpcBoatStateMsg.Entry> _urgentBatch =
            new List<NpcBoatStateMsg.Entry>(NpcBoatStateMsg.MaxPerPacket * 2);
        private readonly List<Vector3> _actorPositions = new List<Vector3>(8);
        private readonly NpcBoatStateMsg _outboundNpc = new NpcBoatStateMsg();
        private readonly NpcBoatStateMsg.Entry[][] _batchArrays = new NpcBoatStateMsg.Entry[NpcBoatStateMsg.MaxPerPacket + 1][];
        private static readonly AccessTools.FieldRef<NPCBoatController, BoatHorizon> NpcHorizonRef = SafeHorizonRef();

        private static AccessTools.FieldRef<NPCBoatController, BoatHorizon> SafeHorizonRef()
        {
            try { return AccessTools.FieldRefAccess<NPCBoatController, BoatHorizon>("horizon"); }
            catch { return null; }
        }

        private struct SlavedSail
        {
            public Rigidbody Rb;
            public bool PrevKinematic;
            public RigidbodyInterpolation PrevInterp;
        }

        private sealed class ClientBoat
        {
            public NPCBoatController Controller;
            public Rigidbody Rb;
            public bool PrevKinematic;
            public RigidbodyInterpolation PrevInterp;
            public bool Engaged;
            public Vector3 Velocity;
            public SlavedSail[] Sails;
            public Vector3 LastPos;
            public Quaternion LastRot;
            public bool HasLastSample;
            public float LastRecvUnscaled = float.NegativeInfinity;
            public float SilentSeconds;
            public readonly NetTransform Net = new NetTransform { SmoothUnderruns = true };
            public PlayerPlaybackClock Playback;
            public long LatestTick = long.MinValue;
            public int Target = int.MinValue;
            public int Dock = int.MinValue;
        }

        private readonly Dictionary<int, ClientBoat> _client = new Dictionary<int, ClientBoat>();
        private readonly List<int> _staleSlots = new List<int>();
        private readonly Dictionary<int, long> _expiredTicks = new Dictionary<int, long>();
        private Coroutine _afterPhysicsRoutine;
        private int _engagedLogged = -1;
        private Runtime.CoopLog.Repeat _hostReport;
        private Runtime.CoopLog.Repeat _clientReport;

        public NpcBoatSync(CoopNet net)
        {
            _net = net;
            Instance = this;
        }

        /// <summary>Сколько кораблей клиент сейчас ведёт по сети. Для оверлея и дампа.</summary>
        public int SlavedCount => _client.Count;

        // Хост: сбор и рассылка

        public void TickHost()
        {
            if (!SessionGateway.IsConnected(_net))
            {
                _sent.Clear();
                if (_client.Count > 0) ReleaseSlavedBoats();
                return;
            }
            if (!SessionGateway.IsBubbleLeader(_net))
            {
                if (_sent.Count > 0) _sent.Clear();
                if (!SessionGateway.IsBubbleMember(_net) && _client.Count > 0) ReleaseSlavedBoats();
                return;
            }
            if (_client.Count > 0) ReleaseSlavedBoats();
            if (!InWorld() || !CoordSpace.Ready)
            {
                _sent.Clear();
                return;
            }

            // На паузе хоста мир стоит, ИИ не считается и клиент всё равно заморожен
            // (см. HostPauseSync) — гнать keepalive в это время незачем.
            float interval = 1f / Mathf.Max(1f, SendHz);
            if (Time.unscaledTime - _sendStamp < interval) return;
            _sendStamp = Time.unscaledTime;

            try
            {
                if (!NpcBoatLocator.TryNetworkBoats(out var boats))
                {
                    _sent.Clear();
                    return;
                }

                FlushNpcBaselines(boats);
                if (Time.timeScale <= 0.0001f || boats.Length == 0) return;
                CollectActorPositions(_actorPositions);
                _urgentBatch.Clear();
                // Reserve part of the final packet for the dormant round robin,
                // even if more moving actors qualify than fit in this tick.
                int urgentCap = NpcBoatStateMsg.MaxPerPacket * MaxUrgentBatches - MaxKeepalivePerTick;
                int slots = Math.Min(boats.Length, ushort.MaxValue + 1);
                for (int scanned = 0; scanned < slots && _urgentBatch.Count < urgentCap; scanned++)
                {
                    int idx = NpcBoatRouting.NextSlot(ref _urgentCursor, slots);
                    var c = boats[idx];
                    if (c == null) continue;
                    if (IsUrgentBoat(idx, c, out var prev) && NeedsSend(prev, c))
                        _urgentBatch.Add(Capture(idx, c));
                }

                int sentUrgent = 0;
                int urgentSentBatches = 0;
                while (sentUrgent < _urgentBatch.Count && urgentSentBatches < MaxUrgentBatches)
                {
                    _batch.Clear();
                    int take = Mathf.Min(NpcBoatStateMsg.MaxPerPacket, _urgentBatch.Count - sentUrgent);
                    for (int k = 0; k < take; k++) _batch.Add(_urgentBatch[sentUrgent + k]);
                    sentUrgent += take;
                    urgentSentBatches++;

                    // Fill leftover space in the final urgent packet with round-robin dormant keepalives.
                    if (sentUrgent >= _urgentBatch.Count && _batch.Count < NpcBoatStateMsg.MaxPerPacket)
                        AppendDormantKeepalives(boats, Mathf.Min(MaxKeepalivePerTick, NpcBoatStateMsg.MaxPerPacket - _batch.Count));

                    SendNpcBatch();
                }

                if (_urgentBatch.Count == 0)
                {
                    _batch.Clear();
                    AppendDormantKeepalives(boats, MaxKeepalivePerTick);
                    if (_batch.Count > 0) SendNpcBatch();
                }
            }
            catch (Exception e)
            {
                Plugin.Logger.ReportError("[NpcBoatSync] Host capture failed", e.Message, ref _hostReport);
            }
        }

        private void AppendDormantKeepalives(IReadOnlyList<NPCBoatController> boats, int budget)
        {
            if (budget <= 0 || boats.Count == 0) return;
            int scanned = 0;
            int added = 0;
            int i = _rotateStart >= boats.Count ? 0 : _rotateStart;
            float now = Time.unscaledTime;
            while (scanned < boats.Count && added < budget && _batch.Count < NpcBoatStateMsg.MaxPerPacket)
            {
                var c = boats[i];
                if (i <= ushort.MaxValue && c != null && !IsUrgentBoat(i, c, out var prev) && (prev == null || now - prev.Stamp >= KeepaliveSec))
                {
                    _batch.Add(Capture(i, c));
                    added++;
                }
                i++;
                if (i >= boats.Count) i = 0;
                scanned++;
            }
            _rotateStart = i;
        }

        private void SendNpcBatch()
        {
            int count = _batch.Count;
            if (count == 0) return;
            var arr = _batchArrays[count] ?? (_batchArrays[count] = new NpcBoatStateMsg.Entry[count]);
            _batch.CopyTo(arr);
            _outboundNpc.Tick = _net.Clock.ServerTick;
            _outboundNpc.Boats = arr;
            PublishNpcState(_outboundNpc, DeliveryMethod.Unreliable);
        }

        private void PublishNpcState(NpcBoatStateMsg state, DeliveryMethod method)
        {
            var dedicated = Runtime.CoopBehaviour.Instance?.Dedicated;
            if (SessionGateway.IsDedicatedPlaying && dedicated?.SupportsStampedNpcBoats == true)
            {
                var route = dedicated.AuthorityInternal;
                if (!route.HasBubbleAssignment || !route.IsBubbleLeader || route.LeaderNetId != dedicated.AssignedNetId) return;
                _npcBody.Reset();
                state.Serialize(_npcBody);
                dedicated.Send(new RelayStampedEnvelopeMsg
                {
                    BubbleId = route.ActiveBubbleId, BubbleEpoch = route.ActiveBubbleEpoch,
                    TrueSenderNetId = dedicated.AssignedNetId, InnerMsgType = MsgType.NpcBoatState,
                    InnerPayload = _npcBody.CopyData(),
                }, method);
            }
            else SessionGateway.Send(_net, state, method);
        }

        internal void QueueClassicBaseline(NetPeer peer)
        {
            if (peer == null || !SessionGateway.IsP2PHost(_net) || !_net.CanPeerExchangeItems(peer)) return;
            // Keep the queue bounded even in a scene with unavailable native
            // slots where no baseline can yet be drained.
            _classicBaselineKeys.Clear();
            _classicBaselineKeys.AddRange(_pendingClassicBaselines.Keys);
            foreach (var pending in _classicBaselineKeys)
                if (pending.ConnectionState != ConnectionState.Connected)
                    _pendingClassicBaselines.Remove(pending);
            _classicBaselineKeys.Clear();
            _pendingClassicBaselines[peer] = 0;
        }

        internal void OnDedicatedProducerChanged()
        {
            // Previous kinematic replicas belong to another producer. A modern
            // observer deliberately receives no unstamped legacy samples, so
            // retaining those replicas here would suppress native AI forever.
            ReleaseSlavedBoats();
            _expiredTicks.Clear();
            _sent.Clear();
            _dedicatedBaselineCursor = -1;
        }

        internal void QueueDedicatedBaseline() => _dedicatedBaselineCursor = 0;

        private void FlushNpcBaselines(NPCBoatController[] boats)
        {
            int budget = BaselineBatchesPerTick;
            int slots = Math.Min(boats.Length, ushort.MaxValue + 1);
            if (SessionGateway.IsDedicatedPlaying)
            {
                if (_dedicatedBaselineCursor < 0) return;
                DrainNpcBaseline(boats, slots, ref _dedicatedBaselineCursor, ref budget, null);
                if (_dedicatedBaselineCursor >= slots) _dedicatedBaselineCursor = -1;
                return;
            }

            if (_pendingClassicBaselines.Count == 0) return;
            _classicBaselineKeys.Clear();
            _classicBaselineKeys.AddRange(_pendingClassicBaselines.Keys);
            foreach (var peer in _classicBaselineKeys)
            {
                if (peer.ConnectionState != ConnectionState.Connected || !_net.CanPeerExchangeItems(peer))
                {
                    _pendingClassicBaselines.Remove(peer);
                    continue;
                }
                if (budget <= 0) continue;
                int cursor = _pendingClassicBaselines[peer];
                DrainNpcBaseline(boats, slots, ref cursor, ref budget, peer);
                if (cursor >= slots) _pendingClassicBaselines.Remove(peer);
                else _pendingClassicBaselines[peer] = cursor;
            }
            _classicBaselineKeys.Clear();
        }

        private void DrainNpcBaseline(NPCBoatController[] boats, int slots, ref int cursor, ref int budget, NetPeer peer)
        {
            while (cursor < slots && budget > 0)
            {
                _batch.Clear();
                while (cursor < slots && _batch.Count < NpcBoatStateMsg.MaxPerPacket)
                {
                    int index = cursor++;
                    var boat = boats[index];
                    if (boat != null) _batch.Add(Capture(index, boat, remember: false));
                }
                if (_batch.Count == 0) continue;
                var baseline = new NpcBoatStateMsg { Tick = _net.Clock.ServerTick, Boats = _batch.ToArray() };
                if (peer != null) peer.Send(baseline, DeliveryMethod.ReliableOrdered);
                else PublishNpcState(baseline, DeliveryMethod.ReliableOrdered);
                --budget;
            }
        }

        private void CollectActorPositions(List<Vector3> into)
        {
            into.Clear();
            try
            {
                if (Refs.charController != null) into.Add(Refs.charController.transform.position);
            }
            catch { }
            try { Runtime.CoopBehaviour.Instance?.Players?.CollectRemotePositions(into); }
            catch { }
        }

        private static bool WithinActorRadius(Vector3 pos, List<Vector3> actors)
        {
            for (int i = 0; i < actors.Count; i++)
            {
                if ((pos - actors[i]).sqrMagnitude <= UrgentRadiusSq) return true;
            }
            return false;
        }

        private bool IsUrgentBoat(int index, NPCBoatController c, out HostEntry prev)
        {
            if (!_sent.TryGetValue(index, out prev)) return true;
            if (HasMotionOrAiChange(prev, c)) return true;
            if (prev.Rb != null && !prev.Rb.isKinematic && prev.Rb.velocity.sqrMagnitude > 0.04f) return true;
            var horizon = ResolveHorizon(prev, c);
            if (horizon != null && horizon.closeToPlayer) return true;
            return WithinActorRadius(c.transform.position, _actorPositions);
        }

        private static BoatHorizon ResolveHorizon(HostEntry entry, NPCBoatController c)
        {
            if (entry != null && ReferenceEquals(entry.Controller, c) && entry.Horizon != null)
                return entry.Horizon;
            BoatHorizon h = null;
            try
            {
                if (NpcHorizonRef != null) h = NpcHorizonRef(c);
                if (h == null) h = c.GetComponentInChildren<BoatHorizon>(true);
            }
            catch { }
            if (entry != null && ReferenceEquals(entry.Controller, c)) entry.Horizon = h;
            return h;
        }

        private static bool HasMotionOrAiChange(HostEntry prev, NPCBoatController c)
        {
            if (prev == null || !ReferenceEquals(prev.Controller, c)) return true;
            if (c.currentTargetIndex != prev.Target || c.currentDockIndex != prev.Dock) return true;
            Transform t = c.transform;
            if ((t.position - prev.Pos).sqrMagnitude > PosEpsilon * PosEpsilon) return true;
            if (Quaternion.Angle(t.rotation, prev.Rot) > RotEpsilonDeg) return true;
            return false;
        }

        private static bool NeedsSend(HostEntry prev, NPCBoatController c)
            => prev == null || Time.unscaledTime - prev.Stamp >= KeepaliveSec || HasMotionOrAiChange(prev, c);

        private NpcBoatStateMsg.Entry Capture(int index, NPCBoatController c, bool remember = true)
        {
            Transform t = c.transform;
            Rigidbody rb;
            if (remember)
            {
                if (!_sent.TryGetValue(index, out var prev)) { prev = new HostEntry(); _sent[index] = prev; }
                if (!ReferenceEquals(prev.Controller, c))
                {
                    prev.Controller = c;
                    prev.Rb = c.GetComponent<Rigidbody>();
                    prev.Horizon = null;
                    ResolveHorizon(prev, c);
                }
                rb = prev.Rb;
                prev.Pos = t.position;
                prev.Rot = t.rotation;
                prev.Target = c.currentTargetIndex;
                prev.Dock = c.currentDockIndex;
                prev.Stamp = Time.unscaledTime;
            }
            else rb = c.GetComponent<Rigidbody>(); // unicast baselines never affect broadcast change detection

            return new NpcBoatStateMsg.Entry
            {
                Index = (ushort)index,
                RealPos = CoordSpace.LocalToReal(t.position),
                Rot = t.rotation,
                // Скорость — величина разностная, сдвиг плавающего начала координат в неё не входит,
                // поэтому переводить её в реальное пространство не нужно.
                RealVel = rb != null && !rb.isKinematic ? rb.velocity * Mathf.Max(0f, Time.timeScale) : Vector3.zero,
                TargetIndex = ToShort(c.currentTargetIndex),
                DockIndex = ToShort(c.currentDockIndex),
                ParkedTimer = c.parkedTimer,
            };
        }

        private static short ToShort(int v)
        {
            if (v < short.MinValue) return short.MinValue;
            if (v > short.MaxValue) return short.MaxValue;
            return (short)v;
        }

        // Клиент: приём и применение

        public void OnNpcBoatState(NpcBoatStateMsg msg, LiteNetLib.NetPeer fromPeer)
        {
            if (!SessionGateway.IsBubbleMember(_net) || !SessionGateway.IsFromServerOrHost(_net, fromPeer) || msg == null || msg.Boats == null) return;
            var dedicated = Runtime.CoopBehaviour.Instance?.Dedicated;
            if (SessionGateway.IsDedicatedActive && dedicated?.SupportsStampedNpcBoats == true &&
                dedicated.Bubbles.CurrentEnvelopeSenderNetId == 0) return;
            if (!InWorld() || !NpcBoatLocator.TryNetworkBoats(out var boats)) return;

            try
            {
                double localNow = _net.Clock.LocalTimeMs;
                double serverNow = localNow + _net.Clock.OffsetMs;
                for (int i = 0; i < msg.Boats.Length; i++)
                {
                    var e = msg.Boats[i];
                    if (_expiredTicks.TryGetValue(e.Index, out long expiredTick) && msg.Tick <= expiredTick) continue;
                    var cb = Engage(boats, e.Index);
                    if (cb == null) continue;

                    cb.Net.Push(msg.Tick, e.RealPos, e.Rot, e.RealVel);
                    if (msg.Tick <= cb.LatestTick) continue;
                    bool keepalive = false;
                    if (cb.HasLastSample)
                    {
                        float gapMs = Mathf.Max((Time.unscaledTime - cb.LastRecvUnscaled) * 1000f, msg.Tick - cb.LatestTick);
                        bool smallDelta = (e.RealPos - cb.LastPos).sqrMagnitude <= 0.04f &&
                            Quaternion.Angle(e.Rot, cb.LastRot) <= 1.5f;
                        bool lowVel = e.RealVel.sqrMagnitude <= 0.04f;
                        if (gapMs >= 350f && smallDelta && lowVel) keepalive = true;
                    }
                    cb.LastPos = e.RealPos;
                    cb.LastRot = e.Rot;
                    cb.HasLastSample = true;
                    _expiredTicks.Remove(e.Index);
                    cb.SilentSeconds = 0f;
                    cb.LastRecvUnscaled = Time.unscaledTime;
                    cb.LatestTick = msg.Tick;
                    if (keepalive) cb.Playback.ObserveIdle(msg.Tick, serverNow, localNow);
                    else cb.Playback.Observe(msg.Tick, serverNow, localNow);
                    MirrorAi(cb, e);
                }

                if (_engagedLogged != _client.Count)
                {
                    _engagedLogged = _client.Count;
                    Plugin.Logger.LogInfo("[NpcBoatSync] slaving " + _client.Count + " AI boats by native save slot");
                }
            }
            catch (Exception e)
            {
                Plugin.Logger.ReportError("[NpcBoatSync] Could not apply AI boat state", e.Message,
                                          ref _clientReport);
            }
        }

        /// <summary>
        /// Переводит лодку под сетевое ведение: физику глушим, дальше её двигают только снапшоты.
        /// <c>NPCBoatController</c> при этом НЕ отключаем — его <c>FixedUpdate</c> на кинематическом
        /// теле становится пустышкой сам собой, а <c>Update</c> нужен: именно он анимирует паруса из
        /// зеркалимых нами полей ИИ.
        /// </summary>
        private ClientBoat Engage(NPCBoatController[] boats, int index)
        {
            ClientBoat cb;
            if (_client.TryGetValue(index, out cb))
            {
                if (NpcBoatLocator.OwnsSlot(boats, index, cb.Controller)) return cb;
                ReleaseSlavedBoat(cb, inheritVelocity: false);
                _client.Remove(index);
            }

            var c = NpcBoatLocator.At(boats, index);
            if (c == null) return null;

            cb = new ClientBoat { Controller = c, Rb = c.GetComponent<Rigidbody>(),
                Playback = new PlayerPlaybackClock(MinimumPlaybackDelay) };
            if (cb.Rb != null)
            {
                cb.PrevKinematic = cb.Rb.isKinematic;
                cb.PrevInterp = cb.Rb.interpolation;
                cb.Rb.isKinematic = true;
                cb.Rb.interpolation = RigidbodyInterpolation.None;
            }
            var sailComponents = c.GetComponentsInChildren<Sail>(true);
            if (sailComponents != null && sailComponents.Length > 0)
            {
                var list = new List<SlavedSail>(sailComponents.Length);
                for (int s = 0; s < sailComponents.Length; s++)
                {
                    if (sailComponents[s] == null) continue;
                    var srb = sailComponents[s].GetComponent<Rigidbody>();
                    if (srb == null) continue;
                    list.Add(new SlavedSail
                    {
                        Rb = srb,
                        PrevKinematic = srb.isKinematic,
                        PrevInterp = srb.interpolation
                    });
                    srb.isKinematic = true;
                    srb.interpolation = RigidbodyInterpolation.None;
                    NpcBoatPatches.AddSlavedSailBody(srb);
                }
                if (list.Count > 0) cb.Sails = list.ToArray();
            }
            cb.Engaged = true;
            _client[index] = cb;
            EnsureAfterPhysicsCoroutine();
            return cb;
        }

        private void EnsureAfterPhysicsCoroutine()
        {
            if (_afterPhysicsRoutine != null) return;
            var coop = Runtime.CoopBehaviour.Instance;
            if (coop != null) _afterPhysicsRoutine = coop.StartCoroutine(AfterPhysicsLoop());
        }

        private static bool PauseRemoteMotion()
        {
            var pause = Runtime.CoopBehaviour.Instance?.HostPause;
            // Pure Settling still allows hull convergence, as for player boats.
            return Time.timeScale <= 0.0001f || (pause?.Frozen == true &&
                (!pause.HasState || (pause.Reasons & ~WorldPauseReason.Settling) != WorldPauseReason.None));
        }

        private System.Collections.IEnumerator AfterPhysicsLoop()
        {
            var wait = new WaitForFixedUpdate();
            while (SessionGateway.IsBubbleMember(_net) && SessionGateway.IsConnected(_net) && _client.Count > 0)
            {
                yield return wait;
                if (!SessionGateway.IsBubbleMember(_net) || !SessionGateway.IsConnected(_net) || _client.Count == 0) break;
                if (!NpcBoatLocator.TryNetworkBoats(out var boats)) continue;
                bool paused = PauseRemoteMotion();
                foreach (var binding in _client)
                {
                    var cb = binding.Value;
                    if (!cb.Engaged || cb.Rb == null || !cb.Rb.isKinematic ||
                        !NpcBoatLocator.OwnsSlot(boats, binding.Key, cb.Controller)) continue;
                    cb.Rb.velocity = paused ? Vector3.zero : cb.Velocity;
                    if (paused) cb.Rb.angularVelocity = Vector3.zero;
                }
            }
            _afterPhysicsRoutine = null;
        }

        private static void RestoreSails(ClientBoat cb)
        {
            if (cb?.Sails == null) return;
            for (int i = 0; i < cb.Sails.Length; i++)
            {
                var s = cb.Sails[i];
                if (s.Rb == null) continue;
                try
                {
                    NpcBoatPatches.RemoveSlavedSailBody(s.Rb);
                    s.Rb.isKinematic = s.PrevKinematic;
                    s.Rb.interpolation = s.PrevInterp;
                }
                catch { }
            }
            cb.Sails = null;
        }

        /// <summary>
        /// Переносит входы ИИ. Путевые точки резолвим только при смене индекса: <c>GetWaypointTransform</c>
        /// сам отдаёт null для -1, так что «нет цели» и «не пришвартован» выражаются штатно.
        /// </summary>
        private void MirrorAi(ClientBoat cb, NpcBoatStateMsg.Entry e)
        {
            var c = cb.Controller;
            if (c == null) return;

            c.parkedTimer = e.ParkedTimer;

            if (cb.Target != e.TargetIndex)
            {
                cb.Target = e.TargetIndex;
                c.currentTargetIndex = e.TargetIndex;
                c.currentTarget = Waypoint(e.TargetIndex);
            }
            if (cb.Dock != e.DockIndex)
            {
                cb.Dock = e.DockIndex;
                c.currentDockIndex = e.DockIndex;
                c.currentDock = Waypoint(e.DockIndex);
            }
        }

        private static Transform Waypoint(int index)
        {
            try
            {
                var mgr = NPCBoatWaypointManager.instance;
                return mgr != null ? mgr.GetWaypointTransform(index) : null;
            }
            catch { return null; }
        }

        private float MinimumPlaybackDelay => 1000f / Mathf.Max(1f, SendHz) + 25f;

        /// <summary>Ведём корпуса. Отдельным шагом кадра, потому что снапшоты приходят реже кадров.</summary>
        public void ApplyRemote()
        {
            if (!SessionGateway.IsBubbleMember(_net) || !SessionGateway.IsConnected(_net))
            {
                if (_client.Count > 0) ReleaseSlavedBoats();
                return;
            }
            if (_client.Count == 0) return;
            if (!InWorld() || !NpcBoatLocator.TryNetworkBoats(out var boats))
            {
                ReleaseSlavedBoats();
                return;
            }
            bool paused = !CoordSpace.Ready || PauseRemoteMotion();
            float lease = NpcBoatRouting.SlotLeaseSeconds(boats.Length, MaxKeepalivePerTick, SendHz);
            _staleSlots.Clear();
            foreach (var binding in _client)
            {
                var cb = binding.Value;
                if (!NpcBoatLocator.OwnsSlot(boats, binding.Key, cb.Controller))
                    _staleSlots.Add(binding.Key);
                else if (NpcBoatRouting.AdvanceLease(ref cb.SilentSeconds, Time.unscaledDeltaTime, paused, lease))
                {
                    _expiredTicks[binding.Key] = cb.LatestTick;
                    _staleSlots.Add(binding.Key);
                }
            }
            foreach (int index in _staleSlots)
            {
                ReleaseSlavedBoat(_client[index], inheritVelocity: false);
                _client.Remove(index);
            }
            _staleSlots.Clear();
            if (_client.Count == 0 || !CoordSpace.Ready) return;
            if (paused)
            {
                foreach (var cb in _client.Values)
                {
                    if (!cb.Engaged) continue;
                    cb.Velocity = Vector3.zero;
                    if (cb.Rb == null || !cb.Rb.isKinematic) continue;
                    cb.Rb.velocity = Vector3.zero;
                    cb.Rb.angularVelocity = Vector3.zero;
                }
                return;
            }

            EnsureAfterPhysicsCoroutine();
            double localNow = _net.Clock.LocalTimeMs;
            double serverNow = localNow + _net.Clock.OffsetMs;
            float invScale = 1f / Mathf.Max(Time.timeScale, 0.0001f);
            foreach (var cb in _client.Values)
            {
                if (cb.Controller == null || !cb.Net.HasData) continue;
                double renderTick = cb.Playback.AdvanceExact(serverNow, localNow, MinimumPlaybackDelay);
                if (!cb.Net.SampleAt(renderTick, out Vector3 pos, out Quaternion rot, out Vector3 vel, usePositionRecovery: true)) continue;
                cb.Controller.transform.SetPositionAndRotation(pos, rot);
                cb.Velocity = vel * invScale;
                if (cb.Rb != null && cb.Rb.isKinematic) cb.Rb.velocity = cb.Velocity;
            }
        }

        private static bool InWorld()
        {
            try { return GameState.playing && !GameState.currentlyLoading; }
            catch { return false; }
        }

        /// <summary>Ведём ли мы эту лодку по сети — спрашивают патчи в <see cref="NpcBoatPatches"/>.</summary>
        public bool IsSlaved(Transform boatRoot)
        {
            if (boatRoot == null || _client.Count == 0 || !NpcBoatLocator.TryNetworkBoats(out var boats)) return false;
            foreach (var binding in _client)
                if (NpcBoatLocator.OwnsSlot(boats, binding.Key, binding.Value.Controller) &&
                    binding.Value.Controller.transform == boatRoot) return true;
            return false;
        }

        private void ReleaseSlavedBoats()
        {
            if (_afterPhysicsRoutine != null)
            {
                try { Runtime.CoopBehaviour.Instance?.StopCoroutine(_afterPhysicsRoutine); }
                catch { }
                _afterPhysicsRoutine = null;
            }
            foreach (var cb in _client.Values) ReleaseSlavedBoat(cb, inheritVelocity: true);
            NpcBoatPatches.ClearSlavedSailBodies();
            _client.Clear();
            _engagedLogged = -1;
        }

        private static void ReleaseSlavedBoat(ClientBoat cb, bool inheritVelocity)
        {
            RestoreSails(cb);
            if (!cb.Engaged || cb.Rb == null) return;
            try
            {
                cb.Rb.isKinematic = cb.PrevKinematic;
                cb.Rb.interpolation = cb.PrevInterp;
                if (inheritVelocity && !cb.Rb.isKinematic && cb.Velocity.sqrMagnitude > 0f)
                    cb.Rb.velocity = cb.Velocity;
            }
            catch { }
        }

        // Called when a different leader/bubble is assigned, even when this
        // machine stays a follower. Don't interpolate into its new stream
        // using the previous leader's samples or last pose timestamps.
        internal void OnDedicatedAuthorityRouteChanged() => Clear();

        public void Clear()
        {
            ReleaseSlavedBoats();
            _staleSlots.Clear();
            _expiredTicks.Clear();
            _sent.Clear();
            _batch.Clear();
            _urgentBatch.Clear();
            _actorPositions.Clear();
            _rotateStart = _urgentCursor = 0;
            _dedicatedBaselineCursor = -1;
            _pendingClassicBaselines.Clear();
            _classicBaselineKeys.Clear();
            _sendStamp = float.NegativeInfinity;
            NpcBoatLocator.Invalidate();
        }
    }

    /// <summary>
    /// Два патча вокруг <c>BoatHorizon</c>, без которых синхронизация AI-кораблей работает наполовину.
    ///
    /// <b>Хост, <c>DistanceCheck</c>.</b> Ванильный радиус активации меряется до локального игрока, а
    /// ИИ крутится только у хоста. Корабль в 1500 единицах от хоста, но в 50 от гостя, заморожен —
    /// гость видит статую. Постфикс расширяет радиус на всех игроков сразу.
    ///
    /// <b>Клиент, <c>UpdateKinematic</c>.</b> Ваниль каждый кадр возвращает <c>isKinematic = false</c>
    /// ближним лодкам. Для ведомого корпуса это означает, что физика начнёт бороться со снапшотами.
    /// Префикс пропускает вызов для тех лодок, которые ведём мы.
    ///
    /// Оба обработчика глотают свои исключения: бросок отсюда уйдёт в <c>Update</c> движка и сломает
    /// не только нас.
    /// </summary>
    public static class NpcBoatPatches
    {
        internal const string TowableBoatsGuid = "com.nandbrew.towableboats";

        /// <summary>Ванильный радиус из <c>BoatHorizon.DistanceCheck</c>.</summary>
        private const float ActivationRadius = 1000f;

        private static FieldInfo _cooldownField;
        private static AccessTools.FieldRef<BoatHorizon, float> _cooldownRef;
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Transform, Rigidbody> BodyCache =
            new System.Runtime.CompilerServices.ConditionalWeakTable<Transform, Rigidbody>();
        private static readonly List<Vector3> _remotePositions = new List<Vector3>(8);
        private static readonly HashSet<Rigidbody> _slavedSailBodies = new HashSet<Rigidbody>();
        private static readonly AccessTools.FieldRef<Sail, Rigidbody> SailBodyRef = SafeSailBodyRef();
        private static Runtime.CoopLog.Repeat _patchReport;

        private static AccessTools.FieldRef<Sail, Rigidbody> SafeSailBodyRef()
        {
            try { return AccessTools.FieldRefAccess<Sail, Rigidbody>("sailRigidbody"); }
            catch { return null; }
        }

        internal static void AddSlavedSailBody(Rigidbody rb) { if (rb != null) _slavedSailBodies.Add(rb); }
        internal static void RemoveSlavedSailBody(Rigidbody rb) { if (rb != null) _slavedSailBodies.Remove(rb); }
        internal static void ClearSlavedSailBodies() => _slavedSailBodies.Clear();

        public static void Apply(Harmony harmony)
        {
            int ok = 0;
            ok += TryPatch(harmony, "DistanceCheck", nameof(PostDistanceCheck), postfix: true) ? 1 : 0;
            ok += TryPatch(harmony, "UpdateKinematic", nameof(PreUpdateKinematic), postfix: false) ? 1 : 0;
            ok += TryPatchType(harmony, typeof(NPCBoatController), "FixedUpdate", nameof(PreNpcFixedUpdate), postfix: false) ? 1 : 0;
            ok += TryPatchType(harmony, typeof(Sail), "FixedUpdate", nameof(PostSailFixedUpdate), postfix: true) ? 1 : 0;

            try
            {
                _cooldownField = AccessTools.Field(typeof(BoatHorizon), "updateCooldown");
                _cooldownRef = AccessTools.FieldRefAccess<BoatHorizon, float>("updateCooldown");
            }
            catch { _cooldownField = null; _cooldownRef = null; }

            Plugin.Logger.LogInfo("[NpcBoatPatches] NPC & BoatHorizon patches: " + ok + "/4");
            Runtime.PatchHealth.Report("NpcBoat", ok, 4);
        }

        internal static void ApplyTowableBoats(Harmony harmony) =>
            Runtime.PatchHealth.Report("Towable Boats", TryPatchLast(harmony, "UpdateKinematic", nameof(PostUpdateKinematic)) ? 1 : 0, 1);

        /// <summary>A postfix that runs after every other mod's postfix on the method.</summary>
        private static bool TryPatchLast(Harmony harmony, string method, string handler)
        {
            try
            {
                var mi = AccessTools.Method(typeof(BoatHorizon), method);
                if (mi == null) return false;
                var hm = new HarmonyMethod(typeof(NpcBoatPatches).GetMethod(handler, BindingFlags.Static | BindingFlags.NonPublic))
                    { priority = Priority.Last, after = new[] { TowableBoatsGuid } };
                harmony.Patch(mi, postfix: hm);
                return true;
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[NpcBoatPatches] " + method + " (last postfix): " + e.Message);
                return false;
            }
        }

        private static bool TryPatch(Harmony harmony, string method, string handler, bool postfix)
            => TryPatchType(harmony, typeof(BoatHorizon), method, handler, postfix);

        private static bool TryPatchType(Harmony harmony, Type targetType, string method, string handler, bool postfix)
        {
            try
            {
                var mi = AccessTools.Method(targetType, method);
                if (mi == null) return false;
                var hm = new HarmonyMethod(typeof(NpcBoatPatches).GetMethod(
                    handler, BindingFlags.Static | BindingFlags.NonPublic));
                if (postfix) harmony.Patch(mi, postfix: hm);
                else harmony.Patch(mi, prefix: hm);
                return true;
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[NpcBoatPatches] " + targetType.Name + "." + method + ": " + e.Message);
                return false;
            }
        }

        private static void PostDistanceCheck(BoatHorizon __instance)
        {
            try
            {
                if (__instance == null || __instance.closeToPlayer) return;

                var coop = Runtime.CoopBehaviour.Instance;
                if (coop == null || coop.Net == null) return;
                if (!SessionGateway.IsBubbleLeader(coop.Net) || !SessionGateway.IsConnected(coop.Net)) return;
                if (coop.Players == null) return;

                _remotePositions.Clear();
                coop.Players.CollectRemotePositions(_remotePositions);
                if (_remotePositions.Count == 0) return;

                Vector3 at = __instance.transform.position;
                for (int i = 0; i < _remotePositions.Count; i++)
                {
                    if ((_remotePositions[i] - at).sqrMagnitude > ActivationRadius * ActivationRadius)
                        continue;

                    __instance.closeToPlayer = true;
                    // Throttle horizon re-check to 0.5s instead of 0s so distant NPC ships aren't scanned every frame.
                    if (_cooldownRef != null) _cooldownRef(__instance) = 0.5f;
                    else if (_cooldownField != null) _cooldownField.SetValue(__instance, 0.5f);
                    return;
                }
            }
            catch (Exception e)
            {
                Plugin.Logger.ReportError("[NpcBoatPatches] DistanceCheck postfix failed", e.Message,
                                          ref _patchReport);
            }
        }

        /// <summary>
        /// Our prefix skips <c>UpdateKinematic</c> for a body <c>BoatSync</c> drives, but HarmonyX still
        /// runs every other mod's postfix. Towable Boats' postfix sets <c>isKinematic = false</c> on boats
        /// in a tow chain while <c>GameState.sleeping</c>, which turned a client's driven copy into a
        /// simulated body until <c>BoatSync</c> set it back. This runs last and restores the flag
        /// before any physics steps run on the driven body.
        /// </summary>
        private static Rigidbody CachedBody(Transform parent)
        {
            if (parent == null) return null;
            if (BodyCache.TryGetValue(parent, out var cached) && cached != null) return cached;
            var body = parent.GetComponent<Rigidbody>();
            if (body != null) BodyCache.GetValue(parent, _ => body);
            return body;
        }

        internal static void ClearCooldown(BoatHorizon horizon)
        {
            if (horizon == null) return;
            try
            {
                if (_cooldownRef != null) _cooldownRef(horizon) = 0f;
                else if (_cooldownField != null) _cooldownField.SetValue(horizon, 0f);
            }
            catch { }
        }

        private static void PostUpdateKinematic(BoatHorizon __instance)
        {
            try
            {
                if (__instance == null) return;
                Transform parent = __instance.transform.parent;
                Rigidbody body = CachedBody(parent);
                if (body == null || body.isKinematic) return;
                var coop = Runtime.CoopBehaviour.Instance;
                var boats = coop?.Boats;
                if ((boats != null && boats.DrivesBody(body)) ||
                    (coop?.Dedicated != null && coop.Dedicated.FarBoats.DrivesBody(parent)) ||
                    NpcBoatSync.Instance?.IsSlaved(parent) == true ||
                    BetterNpcBoatsCompat.IsSlaved(parent))
                    body.isKinematic = true;
            }
            catch (Exception e)
            {
                Plugin.Logger.ReportError("[NpcBoatPatches] UpdateKinematic postfix failed", e.Message,
                                          ref _patchReport);
            }
        }

        private static bool PreUpdateKinematic(BoatHorizon __instance)
        {
            try
            {
                if (__instance == null) return true;
                var coop = Runtime.CoopBehaviour.Instance;
                if (coop == null) return true;
                bool clientOrDed = (coop.Net != null && coop.Net.Role == Role.Client && coop.Net.State == LinkState.Connected) || coop.IsDedicatedPlaying;
                if (!clientOrDed) return true;
                // BoatHorizon висит на дочернем объекте: корпус с Rigidbody — его родитель.
                Transform body = __instance.transform.parent;
                var sync = NpcBoatSync.Instance;
                if ((sync != null && sync.IsSlaved(body)) || BetterNpcBoatsCompat.IsSlaved(body)) return false;
                if (coop.Dedicated != null && coop.Dedicated.FarBoats.DrivesBody(body)) return false;
                // Лодка игроков у клиента: её тело ведёт BoatSync, кинематика — его.
                var boats = coop.Boats;
                var rb = CachedBody(body);
                return boats == null || rb == null || !boats.DrivesBody(rb);
            }
            catch (Exception e)
            {
                Plugin.Logger.ReportError("[NpcBoatPatches] UpdateKinematic prefix failed", e.Message,
                                          ref _patchReport);
                return true;
            }
        }

        private static bool PreNpcFixedUpdate(NPCBoatController __instance)
        {
            try
            {
                if (__instance == null) return true;
                return NpcBoatSync.Instance?.IsSlaved(__instance.transform) != true;
            }
            catch (Exception e)
            {
                Plugin.Logger.ReportError("[NpcBoatPatches] NPCBoatController.FixedUpdate prefix failed", e.Message,
                                          ref _patchReport);
                return true;
            }
        }

        private static void PostSailFixedUpdate(Sail __instance)
        {
            try
            {
                if (__instance == null || _slavedSailBodies.Count == 0) return;
                Rigidbody rb = SailBodyRef != null ? SailBodyRef(__instance) : __instance.GetComponent<Rigidbody>();
                if (rb != null && !rb.isKinematic && _slavedSailBodies.Contains(rb))
                    rb.isKinematic = true;
            }
            catch (Exception e)
            {
                Plugin.Logger.ReportError("[NpcBoatPatches] Sail.FixedUpdate postfix failed", e.Message,
                                          ref _patchReport);
            }
        }
    }
}
