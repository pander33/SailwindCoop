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

        private readonly NetClock _clock;

        /// <summary>Частота снапшотов. Корабли ИИ тихоходны, 5 Гц с интерполяцией хватает.</summary>
        public float SendHz = 5f;

        /// <summary>Пороги отправки: ниже них движение неразличимо, а канал занимать незачем.</summary>
        private const float PosEpsilon = 0.1f;
        private const float RotEpsilonDeg = 1f;
        private const float UrgentRadiusSq = 1500f * 1500f;
        private const int BaselineBatchesPerTick = 3;
        private readonly NetDataWriter _npcBody = new NetDataWriter();
        private int _urgentCursor, _dedicatedBaselineCursor = -1;
        private const int MaxKeepalivePerTick = NpcBoatRouting.LiveKeepaliveLimit;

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
            new List<NpcBoatStateMsg.Entry>(NpcBoatRouting.LiveUrgentLimit);
        private readonly List<NpcBoatStateMsg.Entry> _dormantBatch =
            new List<NpcBoatStateMsg.Entry>(MaxKeepalivePerTick);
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
            public BoatHorizon Horizon;
            public bool PrevKinematic;
            public RigidbodyInterpolation PrevInterp;
            public bool Engaged;
            public bool HasAppliedPose;
            public Vector3 LastAppliedPos;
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
        private int _engagedLogged = -1;
        private Runtime.CoopLog.Repeat _hostReport;
        private Runtime.CoopLog.Repeat _clientReport;

        public NpcBoatSync(NetClock clock)
        {
            _clock = clock ?? throw new ArgumentNullException(nameof(clock));
            Instance = this;
        }

        /// <summary>Сколько кораблей клиент сейчас ведёт по сети. Для оверлея и дампа.</summary>
        public int SlavedCount => _client.Count;

        // Хост: сбор и рассылка

        public void TickHost()
        {
            if (!SessionGateway.IsConnected())
            {
                _sent.Clear();
                NpcBoatPatches.ResetRemoteExtensions();
                if (_client.Count > 0) ReleaseSlavedBoats();
                return;
            }
            if (!SessionGateway.IsBubbleLeader())
            {
                if (_sent.Count > 0) _sent.Clear();
                NpcBoatPatches.ResetRemoteExtensions();
                if (!SessionGateway.IsBubbleMember() && _client.Count > 0) ReleaseSlavedBoats();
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
                // Reserve dormant refreshes across all live packets this tick.
                int urgentCap = NpcBoatRouting.LiveUrgentLimit;
                int slots = Math.Min(boats.Length, ushort.MaxValue + 1);
                for (int scanned = 0; scanned < slots && _urgentBatch.Count < urgentCap; scanned++)
                {
                    int idx = NpcBoatRouting.NextSlot(ref _urgentCursor, slots);
                    var c = boats[idx];
                    if (c == null) continue;
                    if (IsUrgentBoat(idx, c, out var prev) && NeedsSend(prev, c))
                        _urgentBatch.Add(Capture(idx, c));
                }

                CollectDormantKeepalives(boats);
                for (int offset = 0; ;)
                {
                    int count = NpcBoatRouting.FillLivePacket(_urgentBatch, _dormantBatch, offset, _batch);
                    if (count == 0) break;
                    SendNpcBatch();
                    offset += count;
                }
            }
            catch (Exception e)
            {
                Plugin.Logger.ReportError("[NpcBoatSync] Host capture failed", e.Message, ref _hostReport);
            }
        }

        private void CollectDormantKeepalives(IReadOnlyList<NPCBoatController> boats)
        {
            _dormantBatch.Clear();
            if (boats.Count == 0) return;
            int scanned = 0;
            int i = _rotateStart >= boats.Count ? 0 : _rotateStart;
            float now = Time.unscaledTime;
            while (scanned < boats.Count && _dormantBatch.Count < MaxKeepalivePerTick)
            {
                var c = boats[i];
                if (i <= ushort.MaxValue && c != null && !IsUrgentBoat(i, c, out var prev) && (prev == null || now - prev.Stamp >= KeepaliveSec))
                    _dormantBatch.Add(Capture(i, c));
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
            _outboundNpc.Tick = _clock.ServerTick;
            _outboundNpc.MotionRate = BoatSync.CaptureMotionRate();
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
            else SessionGateway.Send(state, method); // Older WorldServer uses the direct frame.
        }

        internal void OnDedicatedProducerChanged()
        {
            // Previous kinematic replicas belong to another producer. A modern
            // observer deliberately receives no unstamped legacy samples, so
            // retaining those replicas here would suppress native AI forever.
            ReleaseSlavedBoats();
            NpcBoatPatches.ResetRemoteExtensions();
            _expiredTicks.Clear();
            _sent.Clear();
            _dedicatedBaselineCursor = -1;
        }

        internal void QueueDedicatedBaseline() => _dedicatedBaselineCursor = 0;

        private void FlushNpcBaselines(NPCBoatController[] boats)
        {
            if (!SessionGateway.IsDedicatedPlaying || _dedicatedBaselineCursor < 0) return;
            int budget = BaselineBatchesPerTick;
            int slots = Math.Min(boats.Length, ushort.MaxValue + 1);
            DrainNpcBaseline(boats, slots, ref _dedicatedBaselineCursor, ref budget);
            if (_dedicatedBaselineCursor >= slots) _dedicatedBaselineCursor = -1;
        }

        private void DrainNpcBaseline(NPCBoatController[] boats, int slots, ref int cursor, ref int budget)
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
                var baseline = new NpcBoatStateMsg { Tick = _clock.ServerTick, Boats = _batch.ToArray(), MotionRate = BoatSync.CaptureMotionRate() };
                PublishNpcState(baseline, DeliveryMethod.ReliableOrdered);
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
            try { Runtime.CoopBehaviour.Instance?.Players?.CollectFreshRemotePositions(into); }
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

        internal static BoatHorizon ResolveHorizon(NPCBoatController c) => ResolveHorizon(null, c);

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
                RealVel = rb != null && !rb.isKinematic ? rb.velocity : Vector3.zero,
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
            if (!SessionGateway.IsBubbleMember() || !SessionGateway.IsFromServer(fromPeer) || msg == null || msg.Boats == null) return;
            var dedicated = Runtime.CoopBehaviour.Instance?.Dedicated;
            if (SessionGateway.IsDedicatedActive && dedicated?.SupportsStampedNpcBoats == true &&
                dedicated.Bubbles.CurrentEnvelopeSenderNetId == 0) return;
            if (!InWorld() || !NpcBoatLocator.TryNetworkBoats(out var boats)) return;

            try
            {
                double localNow = _clock.LocalTimeMs;
                double serverNow = localNow + _clock.OffsetMs;
                for (int i = 0; i < msg.Boats.Length; i++)
                {
                    var e = msg.Boats[i];
                    if (_expiredTicks.TryGetValue(e.Index, out long expiredTick) && msg.Tick <= expiredTick) continue;
                    var cb = Engage(boats, e.Index);
                    if (cb == null) continue;

                    if (cb.HasLastSample && msg.Tick == cb.LatestTick) continue; // same authoritative sample
                    cb.Net.Push(msg.Tick, e.RealPos, e.Rot, e.RealVel * msg.MotionRate);
                    if (cb.HasLastSample && msg.Tick <= cb.LatestTick) continue;
                    // Handover can precede playback or arrive while paused. Keep the
                    // velocity with its own rate, never with a delayed render sample.
                    cb.Velocity = e.RealVel;

                    bool keepalive = false;
                    if (cb.HasLastSample)
                    {
                        float gapMs = Mathf.Max((Time.unscaledTime - cb.LastRecvUnscaled) * 1000f, msg.Tick - cb.LatestTick);
                        bool smallDelta = (e.RealPos - cb.LastPos).sqrMagnitude <= 0.04f &&
                            Quaternion.Angle(e.Rot, cb.LastRot) <= 1.5f;
                        bool lowVel = (e.RealVel * msg.MotionRate).sqrMagnitude <= 0.04f;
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
                Horizon = ResolveHorizon(null, c),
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
            return cb;
        }

        private static bool PauseRemoteMotion()
        {
            var pause = Runtime.CoopBehaviour.Instance?.HostPause;
            // Pure Settling still allows hull convergence, as for player boats.
            return Time.timeScale <= 0.0001f || (pause?.Frozen == true &&
                (!pause.HasState || (pause.Reasons & ~WorldPauseReason.Settling) != WorldPauseReason.None));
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

        private const float FollowerHorizonJumpMetersSq = 250f * 250f;

        internal static bool ShouldRefreshFollowerHorizon(bool hasAppliedPose, bool isActive,
            Vector3 prevPos, Vector3 newPos, bool hasObserver, Vector3 observerPos, float fullySunkDistance)
        {
            if (!hasAppliedPose) return true;
            if ((newPos - prevPos).sqrMagnitude > FollowerHorizonJumpMetersSq) return true;
            if (!isActive && hasObserver && fullySunkDistance > 0f &&
                (newPos - observerPos).sqrMagnitude < fullySunkDistance * fullySunkDistance)
                return true;
            return false;
        }

        /// <summary>Ведём корпуса. Отдельным шагом кадра, потому что снапшоты приходят реже кадров.</summary>
        public void ApplyRemote()
        {
            if (!SessionGateway.IsBubbleMember() || !SessionGateway.IsConnected())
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
            // A paused presentation is not an authoritative stop. Preserve the
            // last sample and its rate if leadership changes during the pause.
            if (_client.Count == 0 || paused) return;

            double localNow = _clock.LocalTimeMs;
            double serverNow = localNow + _clock.OffsetMs;
            Transform observer = null;
            try { observer = Refs.observerMirror != null ? Refs.observerMirror.transform : null; } catch { }
            bool hasObserver = observer != null;
            Vector3 obsPos = hasObserver ? observer.position : Vector3.zero;
            foreach (var cb in _client.Values)
            {
                if (cb.Controller == null || !cb.Net.HasData) continue;
                double renderTick = cb.Playback.AdvanceExact(serverNow, localNow, MinimumPlaybackDelay);
                if (!cb.Net.SampleAt(renderTick, out Vector3 pos, out Quaternion rot, out _, usePositionRecovery: true)) continue;
                cb.Controller.transform.SetPositionAndRotation(pos, rot);
                if (cb.Horizon != null && ShouldRefreshFollowerHorizon(cb.HasAppliedPose,
                    cb.Controller.gameObject.activeInHierarchy, cb.LastAppliedPos, pos,
                    hasObserver, obsPos, cb.Horizon.fullySunkDistance))
                    NpcBoatPatches.ClearCooldown(cb.Horizon);
                cb.LastAppliedPos = pos;
                cb.HasAppliedPose = true;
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
                // A pause captured before Engage must not replay an old absolute
                // position on the first FixedUpdate after a world shift.
                var switcher = cb.Rb.GetComponent<BoatPhysicsSwitcher>();
                if (switcher != null) switcher.paused = false;
                cb.Rb.isKinematic = cb.PrevKinematic;
                cb.Rb.interpolation = cb.PrevInterp;
                if (inheritVelocity && !cb.Rb.isKinematic)
                {
                    // Native velocity survives a zero presentation rate during pause.
                    cb.Rb.velocity = cb.Velocity;
                    cb.Rb.angularVelocity = Vector3.zero;
                }
                NpcBoatPatches.ClearCooldown(cb.Rb.GetComponentInChildren<BoatHorizon>(true));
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
            NpcBoatPatches.ResetRemoteExtensions();
            NpcBoatPatches.InvalidateNpcHorizonCache();
            _staleSlots.Clear();
            _expiredTicks.Clear();
            _sent.Clear();
            _batch.Clear();
            _urgentBatch.Clear();
            _dormantBatch.Clear();
            _actorPositions.Clear();
            _rotateStart = _urgentCursor = 0;
            _dedicatedBaselineCursor = -1;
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
        private static int _remotePositionsFrame = -1;
        private static int _remotePositionsPeerCount = -1;
        private static Vector3 _remotePositionsOriginZero;
        private static NPCBoatController[] _cachedNpcBoats;
        private static NPCBoatController[] _cachedNpcSlots;
        private static int _cachedBoatSetEpoch = -1;
        private static int _npcCacheCheckedFrame = -1;
        private static float _cachedNpcHorizonsAt = float.NegativeInfinity;
        private static readonly HashSet<BoatHorizon> _nativeNpcHorizons = new HashSet<BoatHorizon>();
        private static readonly HashSet<Rigidbody> _registeredPlayerBodiesScratch = new HashSet<Rigidbody>();
        private static readonly HashSet<BoatHorizon> _remoteExtendedHorizons = new HashSet<BoatHorizon>();
        private static readonly HashSet<Rigidbody> _slavedSailBodies = new HashSet<Rigidbody>();
        private static readonly AccessTools.FieldRef<Sail, Rigidbody> SailBodyRef = SafeSailBodyRef();
        private static Runtime.CoopLog.Repeat _patchReport;
        private static Type _towableSetType;
        private static FieldInfo _towableCleatsField;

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
            ok += TryPatchUpdateKinematic(harmony) ? 1 : 0;
            ok += TryPatchType(harmony, typeof(NPCBoatController), "FixedUpdate", nameof(PreNpcFixedUpdate), postfix: false) ? 1 : 0;
            ok += TryPatchType(harmony, typeof(Sail), "FixedUpdate", nameof(PostSailFixedUpdate), postfix: true) ? 1 : 0;

            try
            {
                _cooldownField = AccessTools.Field(typeof(BoatHorizon), "updateCooldown");
                _cooldownRef = AccessTools.FieldRefAccess<BoatHorizon, float>("updateCooldown");
            }
            catch { _cooldownRef = null; } // Mono may still support the FieldInfo fallback.

            Plugin.Logger.LogInfo("[NpcBoatPatches] NPC & BoatHorizon patches: " + ok + "/4");
            Runtime.PatchHealth.Report("NpcBoat", ok, 4);
        }

        internal static void ApplyTowableBoats(Harmony harmony)
        {
            Runtime.PatchHealth.Report("Towable Boats", _updateKinematicPostPatched ? 1 : 0, 1);
            ApplyTowableCloneGuards(harmony);
        }

        internal static void StripInheritedTowableSets(GameObject clonedBody)
        {
            if (clonedBody == null) return;
            Type setType = ResolveTowableSetType();
            if (setType == null) return;
            try
            {
                Component[] existing = clonedBody.GetComponents(setType);
                // Towable Boats reparents a towed hull's ropes to its tug. Only remove copies
                // under the clone's cleats, never a rope registered by either native owner list.
                Transform towing = clonedBody.transform.Find("towing set");
                // A prototype captured before end-of-frame Destroy contains both the stock
                // button and its replacement. RegisterCleats adds one cleat per button.
                if (towing != null)
                {
                    var seen = new HashSet<Transform>();
                    foreach (var button in towing.GetComponentsInChildren<GPButtonDockMooring>(true))
                        if (button != null && !seen.Add(button.transform))
                            UnityEngine.Object.DestroyImmediate(button);
                }
                var owner = clonedBody.GetComponent<BoatMooringRopes>();
                if (towing != null && owner != null)
                {
                    var set = owner.mooringSet;
                    foreach (var rope in towing.GetComponentsInChildren<PickupableBoatMooringRope>(true))
                    {
                        if (rope == null || (owner.ropes != null && Array.IndexOf(owner.ropes, rope) >= 0)) continue;
                        var saved = rope.GetComponent<SaveableObject>();
                        if (saved != null && set != null && set.ropes != null && Array.IndexOf(set.ropes, saved) >= 0) continue;
                        UnityEngine.Object.DestroyImmediate(rope.gameObject);
                    }
                }
                // The rope of a towed hull holds it by the spring of the tug's cleat, and a copy of that spring
                // still points at the original hull: it would drag a stranger's boat. Leave each cleat as Unmoor does.
                if (towing != null)
                    foreach (var spring in towing.GetComponentsInChildren<SpringJoint>(true))
                    {
                        spring.connectedBody = null;
                        spring.anchor = Vector3.zero;
                        spring.spring = 0f;
                        var cleat = spring.GetComponent<Collider>();
                        if (cleat != null) cleat.enabled = true;
                    }
                for (int i = 0; i < existing.Length; i++)
                    if (existing[i] != null)
                        UnityEngine.Object.DestroyImmediate(existing[i]);
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[NpcBoatPatches] StripInheritedTowableSets: " + e.Message);
            }
        }

        private static Type ResolveTowableSetType()
        {
            if (_towableSetType != null) return _towableSetType;
            try
            {
                if (!BepInEx.Bootstrap.Chainloader.PluginInfos.TryGetValue(TowableBoatsGuid, out var info) || info?.Instance == null)
                    return null;
                _towableSetType = info.Instance.GetType().Assembly.GetType("TowableBoats.TowingSet");
                if (_towableSetType != null)
                    _towableCleatsField = AccessTools.Field(_towableSetType, "cleats");
            }
            catch { _towableSetType = null; }
            return _towableSetType;
        }

        private static void ApplyTowableCloneGuards(Harmony harmony)
        {
            if (harmony == null) return;
            try
            {
                Type setType = ResolveTowableSetType();
                if (setType == null) return;
                Assembly asm = setType.Assembly;
                Type mooringPatchType = asm.GetType("TowableBoats.MooringPatches+MooringSetPatches");
                MethodInfo addSetMethod = mooringPatchType != null ? AccessTools.Method(mooringPatchType, "MooringComponentPatch") : null;
                if (addSetMethod != null)
                    harmony.Patch(addSetMethod, prefix: new HarmonyMethod(typeof(NpcBoatPatches), nameof(PreTowableMooringComponent)));
                MethodInfo unmoorMethod = AccessTools.Method(setType, "UnmoorAllRopes", Type.EmptyTypes);
                MethodInfo updateMethod = AccessTools.Method(setType, "UpdateTowedBoats", Type.EmptyTypes);
                if (_towableCleatsField != null)
                    foreach (var method in new[] { unmoorMethod, updateMethod })
                        if (method != null)
                            harmony.Patch(method, prefix: new HarmonyMethod(typeof(NpcBoatPatches), nameof(PreTowableUnmoorAllRopes)));
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[NpcBoatPatches] TowableBoats clone guard skipped: " + e.Message);
            }
        }

        private static bool PreTowableMooringComponent(MooringSet __0)
        {
            try
            {
                if (_towableSetType == null || __0 == null || __0.transform == null || __0.transform.parent == null)
                    return true;
                return __0.transform.parent.GetComponent(_towableSetType) == null;
            }
            catch { return true; }
        }

        private static void PreTowableUnmoorAllRopes(object __instance)
        {
            try
            {
                if (__instance == null || _towableCleatsField == null) return;
                var cleats = _towableCleatsField.GetValue(__instance) as Array;
                if (cleats == null || cleats.Length == 0) return;
                int liveCount = 0;
                for (int i = 0; i < cleats.Length; i++)
                    if ((cleats.GetValue(i) as UnityEngine.Object) != null)
                        liveCount++;
                if (liveCount == cleats.Length) return;
                Type elemType = cleats.GetType().GetElementType();
                Array pruned = Array.CreateInstance(elemType, liveCount);
                int dst = 0;
                for (int i = 0; i < cleats.Length; i++)
                {
                    object entry = cleats.GetValue(i);
                    if ((entry as UnityEngine.Object) != null)
                        pruned.SetValue(entry, dst++);
                }
                _towableCleatsField.SetValue(__instance, pruned);
            }
            catch { }
        }

        private static bool _updateKinematicPostPatched;

        /// <summary>
        /// Patches <c>BoatHorizon.UpdateKinematic</c> with both our prefix and a last-priority postfix
        /// in one Harmony call so HarmonyX shares <c>__state</c> between them and the postfix runs
        /// unconditionally on stock Sailwind as well as after Towable Boats when present.
        /// </summary>
        private static bool TryPatchUpdateKinematic(Harmony harmony)
        {
            _updateKinematicPostPatched = false;
            try
            {
                var mi = AccessTools.Method(typeof(BoatHorizon), "UpdateKinematic");
                if (mi == null) return false;
                var pre = new HarmonyMethod(typeof(NpcBoatPatches).GetMethod(
                    nameof(PreUpdateKinematic), BindingFlags.Static | BindingFlags.NonPublic));
                var post = new HarmonyMethod(typeof(NpcBoatPatches).GetMethod(
                    nameof(PostUpdateKinematic), BindingFlags.Static | BindingFlags.NonPublic))
                    { priority = Priority.Last, after = new[] { TowableBoatsGuid } };
                harmony.Patch(mi, prefix: pre, postfix: post);
                _updateKinematicPostPatched = true;
                return true;
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[NpcBoatPatches] UpdateKinematic: " + e.Message);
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

        // Only hulls positively registered in SaveLoadManager.npcBoats that are neither
        // PurchasableBoat nor registered player vessels (by transform or shared Rigidbody) qualify.
        // In Sailwind 1.0.7 BoatHorizon.NPCBoat is left false on all 12 vanilla NPC boats.
        internal static bool ClassifyNativeNpcHorizon(bool inNpcRegistry, bool isPurchasable,
            bool isRegisteredPlayerVessel, bool sharesRegisteredPlayerBody)
            => inNpcRegistry && !isPurchasable && !isRegisteredPlayerVessel && !sharesRegisteredPlayerBody;

        internal static bool EvaluateHorizonSwitcher(bool isLeader, bool isNativeNpc, bool closeToPlayer,
            bool wasRemoteExtended, Vector3 at, List<Vector3> actors, bool currentVisible,
            out bool nextVisible, out bool clearCooldown)
        {
            nextVisible = currentVisible;
            clearCooldown = false;
            if (!isLeader || !isNativeNpc) return false;
            bool remoteNear = actors != null && actors.Count > 0 && CrewNearNpc(true, at, actors);
            if (remoteNear)
            {
                if (!currentVisible) nextVisible = true;
                if (!closeToPlayer) clearCooldown = true;
                return nextVisible != currentVisible || clearCooldown;
            }
            if (closeToPlayer && (wasRemoteExtended || !currentVisible))
            {
                clearCooldown = true;
                return true;
            }
            return false;
        }

        internal static bool ShouldReleaseRemoteExtension(bool isStillNativeNpc, bool locallyClose, bool isCurrentBoat)
            => isStillNativeNpc && !locallyClose && !isCurrentBoat;

        private static bool NpcSlotsChanged(NPCBoatController[] boats)
        {
            if (_cachedNpcSlots == null || _cachedNpcSlots.Length != boats.Length) return true;
            for (int i = 0; i < boats.Length; i++)
                if (!ReferenceEquals(_cachedNpcSlots[i], boats[i])) return true;
            return false;
        }

        private static bool IsNativeNpcHorizon(BoatHorizon horizon)
        {
            if (horizon == null) return false;
            if (!NpcBoatLocator.TryNetworkBoats(out var boats) || boats.Length == 0)
            {
                InvalidateNpcHorizonCache();
                return false;
            }
            int frame = Time.frameCount;
            if (_npcCacheCheckedFrame != frame)
            {
                _npcCacheCheckedFrame = frame;
                int boatEpoch = BoatLocator.SetEpoch;
                float now = Time.unscaledTime;
                if (!ReferenceEquals(_cachedNpcBoats, boats) || _cachedBoatSetEpoch != boatEpoch ||
                    now - _cachedNpcHorizonsAt >= 1f || NpcSlotsChanged(boats))
                    RebuildNpcHorizonCache(boats);
            }
            return _nativeNpcHorizons.Contains(horizon);
        }

        private static void RebuildNpcHorizonCache(NPCBoatController[] boats)
        {
            _nativeNpcHorizons.Clear();
            _registeredPlayerBodiesScratch.Clear();
            _cachedNpcBoats = boats;
            if (_cachedNpcSlots == null || _cachedNpcSlots.Length != boats.Length)
                _cachedNpcSlots = new NPCBoatController[boats.Length];
            Array.Copy(boats, _cachedNpcSlots, boats.Length);

            var playerHulls = BoatLocator.FindAllBoats();
            for (int i = 0; i < playerHulls.Count; i++)
            {
                var hull = playerHulls[i];
                if (hull == null) continue;
                var playerBody = BoatSync.FindBody(hull);
                if (playerBody != null) _registeredPlayerBodiesScratch.Add(playerBody);
            }

            for (int i = 0; i < boats.Length; i++)
            {
                var c = boats[i];
                if (c == null) continue;
                var h = NpcBoatSync.ResolveHorizon(c);
                if (h == null) continue;
                Transform root = c.transform;
                Transform ht = h.transform;
                Rigidbody npcBody = CachedBody(ht != null ? ht.parent : null) ?? c.GetComponent<Rigidbody>();
                Transform bodyTransform = npcBody != null ? npcBody.transform : null;
                bool isPurchasable = root.GetComponentInParent<PurchasableBoat>() != null ||
                                     (ht != null && ht.GetComponentInParent<PurchasableBoat>() != null) ||
                                     (bodyTransform != null && bodyTransform.GetComponentInParent<PurchasableBoat>() != null);
                bool isPlayerVessel = BoatLocator.IndexOf(root) != BoatLocator.NoBoat ||
                                      (ht != null && BoatLocator.IndexOf(ht) != BoatLocator.NoBoat) ||
                                      (bodyTransform != null && BoatLocator.IndexOf(bodyTransform) != BoatLocator.NoBoat);
                bool sharesPlayerBody = npcBody != null && _registeredPlayerBodiesScratch.Contains(npcBody);
                if (ClassifyNativeNpcHorizon(true, isPurchasable, isPlayerVessel, sharesPlayerBody))
                    _nativeNpcHorizons.Add(h);
            }
            _registeredPlayerBodiesScratch.Clear();
            _cachedBoatSetEpoch = BoatLocator.SetEpoch;
            _cachedNpcHorizonsAt = Time.unscaledTime;
        }

        internal static void InvalidateNpcHorizonCache()
        {
            _nativeNpcHorizons.Clear();
            _registeredPlayerBodiesScratch.Clear();
            _cachedNpcBoats = null;
            _cachedNpcSlots = null;
            _cachedBoatSetEpoch = -1;
            _npcCacheCheckedFrame = -1;
            _cachedNpcHorizonsAt = float.NegativeInfinity;
            _remotePositionsFrame = -1;
            _remotePositionsPeerCount = -1;
        }

        private static List<Vector3> GetFreshRemotePositions(PlayerSync players)
        {
            int frame = Time.frameCount;
            int peerCount = players.RemoteCount;
            Vector3 originZero = CoordSpace.Ready ? CoordSpace.RealToLocal(Vector3.zero) : Vector3.zero;
            if (_remotePositionsFrame != frame || _remotePositionsPeerCount != peerCount ||
                _remotePositionsOriginZero != originZero)
            {
                _remotePositionsFrame = frame;
                _remotePositionsPeerCount = peerCount;
                _remotePositionsOriginZero = originZero;
                _remotePositions.Clear();
                if (peerCount > 0) players.CollectFreshRemotePositions(_remotePositions);
            }
            return _remotePositions;
        }

        internal static void ResetRemoteExtensions()
        {
            _remotePositionsFrame = -1;
            _remotePositionsPeerCount = -1;
            if (_remoteExtendedHorizons.Count == 0) return;
            // Revalidate classification freshly so a hull that became or now shares a registered
            // player vessel/body is never forced kinematic during remote-extension cleanup.
            _npcCacheCheckedFrame = -1;
            _cachedNpcHorizonsAt = float.NegativeInfinity;
            Transform observer = null;
            try { observer = Refs.observerMirror != null ? Refs.observerMirror.transform : null; } catch { }
            Transform currentBoat = null;
            try { currentBoat = GameState.currentBoat; } catch { }
            foreach (var h in _remoteExtendedHorizons)
            {
                if (h == null) continue;
                try
                {
                    bool stillNpc = IsNativeNpcHorizon(h);
                    if (!stillNpc) continue;
                    ClearCooldown(h);
                    bool locallyClose = observer != null &&
                        (h.transform.position - observer.position).sqrMagnitude <= ActivationRadius * ActivationRadius;
                    bool isCurrent = currentBoat != null && currentBoat == h.transform;
                    if (ShouldReleaseRemoteExtension(stillNpc, locallyClose, isCurrent))
                    {
                        h.closeToPlayer = false;
                        var body = CachedBody(h.transform.parent);
                        if (body != null && !body.isKinematic)
                            body.isKinematic = true;
                    }
                }
                catch { }
            }
            _remoteExtendedHorizons.Clear();
        }

        // DistanceCheck controls native body physics, not just visibility. Nearby crew only extend
        // the NPC simulation radius; they never grant authority over an ordinary player hull.
        private static bool CrewNearNpc(bool nativeNpc, Vector3 at, List<Vector3> actors)
        {
            if (!nativeNpc) return false;
            for (int i = 0; i < actors.Count; i++)
                if ((actors[i] - at).sqrMagnitude <= ActivationRadius * ActivationRadius) return true;
            return false;
        }

        /// <summary>
        /// Evaluates remote-player proximity in <c>BoatHorizonPerformanceSwitcher.SetHidden</c> for
        /// native NPC boats on the bubble leader: keeps &gt;3000 m hulls active when a remote sailor
        /// is within 1000 m, and clears the 10–20 s native <c>DistanceCheck</c> cooldown even when
        /// <paramref name="newState"/> is already true (1000–3000 m band).
        /// </summary>
        internal static void UpdateNpcHorizonVisibility(BoatHorizon horizon, ref bool newState)
        {
            if (horizon == null) return;
            var players = Runtime.CoopBehaviour.Instance?.Players;
            if (players == null || !SessionGateway.IsBubbleLeader())
            {
                if (_remoteExtendedHorizons.Count > 0) ResetRemoteExtensions();
                return;
            }
            if (players.RemoteCount <= 0)
            {
                if (_remoteExtendedHorizons.Count > 0) ResetRemoteExtensions();
                return;
            }
            if (!IsNativeNpcHorizon(horizon)) return;
            bool wasExtended = _remoteExtendedHorizons.Contains(horizon);
            if (horizon.closeToPlayer && newState && !wasExtended) return;

            var positions = GetFreshRemotePositions(players);
            if (!EvaluateHorizonSwitcher(true, true, horizon.closeToPlayer, wasExtended,
                horizon.transform.position, positions, newState, out bool nextVisible, out bool clearCooldown))
                return;
            newState = nextVisible;
            // Retain _remoteExtendedHorizons membership until PostDistanceCheck confirms
            // DistanceCheck actually ran (shipyard mode pauses BoatHorizon.Update) or
            // ResetRemoteExtensions explicitly releases it on leadership/session change.
            if (clearCooldown) ClearCooldown(horizon);
        }

        private static void PostDistanceCheck(BoatHorizon __instance)
        {
            try
            {
                if (__instance == null) return;
                if (__instance.closeToPlayer)
                {
                    _remoteExtendedHorizons.Remove(__instance);
                    return;
                }

                var coop = Runtime.CoopBehaviour.Instance;
                var players = coop?.Players;
                if (players == null || !SessionGateway.IsBubbleLeader())
                {
                    if (_remoteExtendedHorizons.Count > 0) ResetRemoteExtensions();
                    return;
                }

                bool isNpc = IsNativeNpcHorizon(__instance);
                if (!isNpc) return;

                if (players.RemoteCount <= 0)
                {
                    _remoteExtendedHorizons.Remove(__instance);
                    return;
                }

                var positions = GetFreshRemotePositions(players);
                if (positions.Count == 0 || !CrewNearNpc(isNpc, __instance.transform.position, positions))
                {
                    _remoteExtendedHorizons.Remove(__instance);
                    return;
                }

                __instance.closeToPlayer = true;
                _remoteExtendedHorizons.Add(__instance);
                // Throttle horizon re-check so distant NPC ships aren't scanned every frame.
                if (_cooldownRef != null) _cooldownRef(__instance) = 0.5f;
                else if (_cooldownField != null) _cooldownField.SetValue(__instance, 0.5f);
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
            if (BodyCache.TryGetValue(parent, out var cached))
            {
                if (cached != null) return cached;
                BodyCache.Remove(parent);
            }
            var body = parent.GetComponent<Rigidbody>();
            if (body != null) BodyCache.Add(parent, body);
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

        private static void PostUpdateKinematic(BoatHorizon __instance, Rigidbody __state)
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
                    VesselBodyHoldTable.Instance.IsHeld(body) ||
                    ShipyardSync.HoldsPierBody(body) ||
                    MooringSync.HoldsDockBody(body, wasKinematic: __state == body) ||
                    (coop?.Dedicated != null && coop.Dedicated.FarBoats.DrivesBody(parent)) ||
                    NpcBoatSync.Instance?.IsSlaved(parent) == true ||
                    BetterNpcBoatsCompat.IsSlaved(parent) ||
                    LeopardCompat.IsSlaved(parent))
                {
                    body.isKinematic = true;
                    return;
                }
                if (__state == body && coop != null && coop.IsDedicatedPlaying)
                    MooringSpringRebinder.RebindForBody(body);
            }
            catch (Exception e)
            {
                try { Plugin.Logger?.ReportError("[NpcBoatPatches] UpdateKinematic postfix failed", e, ref _patchReport); } catch { }
            }
        }

        private static bool PreUpdateKinematic(BoatHorizon __instance, out Rigidbody __state)
        {
            __state = null;
            try
            {
                if (__instance == null) return true;
                var coop = Runtime.CoopBehaviour.Instance;
                if (coop == null || !coop.IsDedicatedPlaying) return true;
                // BoatHorizon висит на дочернем объекте: корпус с Rigidbody — его родитель.
                Transform body = __instance.transform.parent;
                var sync = NpcBoatSync.Instance;
                if ((sync != null && sync.IsSlaved(body)) || BetterNpcBoatsCompat.IsSlaved(body) ||
                    LeopardCompat.IsSlaved(body)) return false;
                var rb = CachedBody(body);
                if (ShowroomBoatGuard.EnsureHeldIfShowroom(coop, body, rb)) return false;
                if (coop.Dedicated != null && coop.Dedicated.FarBoats.DrivesBody(body)) return false;
                // Лодка игроков у клиента или в HorizonIdle/Staging/Far: её тело держит мод, кинематика — его.
                var boats = coop.Boats;
                if (rb != null && (VesselBodyHoldTable.Instance.IsHeld(rb) || ShipyardSync.HoldsPierBody(rb))) return false;
                if (boats != null && rb != null && boats.DrivesBody(rb)) return false;
                // Another mod's postfix can wake a body even when we skip the
                // original. Remember its cargo-gated state before the dock guard.
                if (rb != null && rb.isKinematic) __state = rb;
                if (rb != null && MooringSync.HoldsDockBody(rb)) return false;
                return true;
            }
            catch (Exception e)
            {
                try { Plugin.Logger?.ReportError("[NpcBoatPatches] UpdateKinematic prefix failed", e, ref _patchReport); } catch { }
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
