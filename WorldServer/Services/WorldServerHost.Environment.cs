using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using LiteNetLib;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        private void HandleOnsenSleepRequest(WorldClientSession session, SleepRequestMsg req)
        {
            if (session.Stage != PeerJoinStage.Playing || req == null || req.Baseline)
                return;
            if (req.Phase != SleepPhase.Awake || req.Address == null || req.Address.Source != SleepSource.Onsen)
                return;
            string path = req.Address.Path ?? "";
            if (string.IsNullOrWhiteSpace(path) || path.Length > 1024 || req.RequestId == 0u)
                return;

            bool newRequest = session.LastOnsenRequestId == 0u ||
                unchecked((int)(req.RequestId - session.LastOnsenRequestId)) > 0;
            if (newRequest)
                session.LastOnsenRequestId = req.RequestId;
            // Protected worlds only project existing legacy entrances here.
            // A legacy notification is not a payment or permission to open a new door.
            bool unlockedHere = !Config.NativeOnsenPurchases && newRequest &&
                Economy.RecordOnsenUnlock(session.PlayerId, path, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            if (unlockedHere)
                _unlockedOnsenPaths.Add(path);
            else if (!_unlockedOnsenPaths.Contains(path))
                return;

            var reply = new SleepStateMsg
            {
                Revision = 1,
                CycleActor = session.NetId,
                CycleId = req.RequestId,
                Phase = SleepPhase.Awake,
                Requester = session.NetId,
                RequestId = req.RequestId,
                Reply = SleepReply.Applied,
                EntranceCommitted = true,
                Entrance = new SleepAddress
                {
                    Source = SleepSource.Onsen,
                    Path = path,
                    InstanceId = req.Address.InstanceId,
                    PrefabIndex = req.Address.PrefabIndex,
                    Timeskip = req.Address.Timeskip,
                },
            };
            foreach (var s in _sessionsById.Values)
            {
                if (s.Stage == PeerJoinStage.Playing && (unlockedHere || s == session))
                    _transport.SendToPeer(s.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, reply);
            }
        }

        private void LoadUnlockedOnsenSidecar()
        {
            if (Config.NativeOnsenPurchases || Database.Sidecars.ContainsKey(EconomyEngine.NativeOnsenAuditKey))
                Economy.ValidateNativeOnsenState();
            _unlockedOnsenPaths.Clear();
            if (!Database.Sidecars.TryGetValue(OnsenSidecarKey, out byte[] bytes) || bytes == null || bytes.Length < 4)
                return;
            try
            {
                using (var ms = new MemoryStream(bytes, writable: false))
                using (var br = new BinaryReader(ms, Encoding.UTF8))
                {
                    int count = br.ReadInt32();
                    if (count < 0 || count > 64) return;
                    for (int i = 0; i < count; i++)
                    {
                        string path = br.ReadString();
                        if (!string.IsNullOrWhiteSpace(path) && path.Length <= 1024)
                            _unlockedOnsenPaths.Add(path);
                    }
                }
            }
            catch { }
        }

        private void SaveUnlockedOnsenSidecar()
        {
            var sorted = new List<string>(_unlockedOnsenPaths);
            sorted.Sort(StringComparer.Ordinal);
            using (var ms = new MemoryStream())
            using (var bw = new BinaryWriter(ms, Encoding.UTF8))
            {
                bw.Write(sorted.Count);
                for (int i = 0; i < sorted.Count; i++)
                    bw.Write(sorted[i] ?? "");
                bw.Flush();
                Database.Sidecars[OnsenSidecarKey] = ms.ToArray();
            }
        }

        private void ReplayUnlockedOnsenToSession(WorldClientSession session)
        {
            if (session == null || _unlockedOnsenPaths.Count == 0)
                return;
            foreach (string path in _unlockedOnsenPaths)
            {
                _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new SleepStateMsg
                {
                    Revision = 1,
                    CycleActor = 1u,
                    CycleId = 1u,
                    Phase = SleepPhase.Awake,
                    Requester = 0u,
                    RequestId = 0u,
                    Reply = SleepReply.Applied,
                    EntranceCommitted = true,
                    Entrance = new SleepAddress
                    {
                        Source = SleepSource.Onsen,
                        Path = path,
                    },
                });
            }
        }

        private float UpdateServerSleepState(
            out bool anyTavernOrHouse,
            out bool allTimeskip,
            out bool allRested,
            out bool allMorningWindow,
            out bool stateChanged)
            => UpdateServerSleepState(CurrentLogicMs(), out anyTavernOrHouse, out allTimeskip, out allRested, out allMorningWindow, out stateChanged);

        private float UpdateServerSleepState(
            long logicNowMs,
            out bool anyTavernOrHouse,
            out bool allTimeskip,
            out bool allRested,
            out bool allMorningWindow,
            out bool stateChanged)
        {
            anyTavernOrHouse = false;
            allTimeskip = true;
            allRested = true;
            allMorningWindow = true;
            stateChanged = false;

            int playing = 0;
            int sleepingCount = 0;
            int afkCount = 0;
            foreach (var s in _sessionsById.Values)
            {
                if (s.Stage != PeerJoinStage.Playing)
                    continue;
                playing++;
                if (s.LastSleepPresenceMs > 0L && logicNowMs - s.LastSleepPresenceMs > 12000L && s.SleepPresenceFlags != 0)
                {
                    s.SleepPresenceFlags = 0;
                    stateChanged = true;
                }
                byte flags = s.SleepPresenceFlags;
                bool sleeping = (flags & (SleepPresenceMsg.InBed | SleepPresenceMsg.Wants)) != 0;
                if (s.PlayerId != Guid.Empty && Database.Players.TryGetValue(s.PlayerId, out PlayerRecord spr) && spr != null)
                    spr.IsSleeping = sleeping;
                if (sleeping)
                {
                    sleepingCount++;
                    anyTavernOrHouse |= (flags & SleepPresenceMsg.Tavern) != 0;
                    allTimeskip &= (flags & SleepPresenceMsg.Timeskip) != 0;
                    allRested &= (flags & SleepPresenceMsg.Rested) != 0;
                    allMorningWindow &= (flags & SleepPresenceMsg.MorningWindow) != 0;
                }
                else if ((flags & SleepPresenceMsg.Afk) != 0)
                {
                    afkCount++;
                    allTimeskip &= (flags & SleepPresenceMsg.Timeskip) != 0;
                }
            }

            int eligibleCount = Math.Max(0, playing - afkCount);
            if (sleepingCount == 0)
            {
                allTimeskip = false;
                allRested = false;
                allMorningWindow = false;
            }

            bool prevWarp = _serverSleepWarpActive;
            float nextMult = 1f;
            bool eligibleAllSleeping = Config.AllowAllOnlineSleepFastForward &&
                                       !_paused &&
                                       eligibleCount > 0 &&
                                       sleepingCount > 0 &&
                                       sleepingCount >= eligibleCount;

            // Native Sleep runs at 16x and Sun adds another 9x during a time skip.
            const float sleepRate = 16f;
            float maxAllowedWarpMult = allTimeskip ? sleepRate * 9f : sleepRate;
            if (eligibleAllSleeping && Events != null && Events.HasSubscribers<SailwindCoop.Server.Contracts.SleepWarpValidatingEvent>())
            {
                var warpEvt = new SailwindCoop.Server.Contracts.SleepWarpValidatingEvent
                {
                    SleepingCount = (byte)Math.Min(255, sleepingCount),
                    EligibleCount = (byte)Math.Min(255, eligibleCount),
                    AfkCount = (byte)Math.Min(255, afkCount),
                    IsTavernWarp = anyTavernOrHouse && allTimeskip,
                    RequestedMultiplier = maxAllowedWarpMult,
                    MaxAllowedMultiplier = maxAllowedWarpMult,
                };
                Events.Publish(warpEvt);
                if (warpEvt.Verdict.IsDenied)
                {
                    eligibleAllSleeping = false;
                }
                else if (warpEvt.MaxAllowedMultiplier >= 1f && warpEvt.MaxAllowedMultiplier < maxAllowedWarpMult)
                {
                    maxAllowedWarpMult = warpEvt.MaxAllowedMultiplier;
                }
            }

            SailwindCoop.Server.Contracts.SleepWarpCompletedEvent completedWarp = null;
            if (!eligibleAllSleeping)
            {
                if (_serverSleepWarpActive)
                {
                    completedWarp = TakeSleepWarpCompletedEvent();
                    stateChanged = true;
                }
            }
            else
            {
                if (!_serverSleepWarpActive)
                {
                    if (!(allRested && !allTimeskip))
                    {
                        _serverSleepWarpActive = true;
                        _warpSleptGameHours = 0.0;
                        _warpTavernMorningReachedPeers.Clear();
                        _warpAllTimeskip = allTimeskip;
                        bool nextTavern = anyTavernOrHouse && allTimeskip;
                        _warpTavern = nextTavern;
                        _warpTavernStartGameHours = nextTavern ? 0.0 : -1.0;
                        stateChanged = true;
                    }
                }
                if (_serverSleepWarpActive)
                {
                    nextMult = maxAllowedWarpMult;
                    _warpAllTimeskip = allTimeskip;
                    bool nextTavern = anyTavernOrHouse && allTimeskip;
                    if (nextTavern && !_warpTavern)
                    {
                        _warpTavernStartGameHours = _warpSleptGameHours;
                        _warpTavernMorningReachedPeers.Clear();
                    }
                    else if (!nextTavern)
                    {
                        _warpTavernStartGameHours = -1.0;
                        _warpTavernMorningReachedPeers.Clear();
                    }
                    _warpTavern = nextTavern;
                }
            }

            byte nextSleepingByte = (byte)Math.Min(255, sleepingCount);
            byte nextEligibleByte = (byte)Math.Min(255, eligibleCount);
            byte nextAfkByte = (byte)Math.Min(255, afkCount);
            if (_clockSleepingCount != nextSleepingByte ||
                _clockEligibleCount != nextEligibleByte ||
                _clockAfkCount != nextAfkByte ||
                prevWarp != _serverSleepWarpActive ||
                Math.Abs(_clockWarpMultiplier - nextMult) > 0.01f)
            {
                stateChanged = true;
            }

            _clockSleepingCount = nextSleepingByte;
            _clockEligibleCount = nextEligibleByte;
            _clockAfkCount = nextAfkByte;
            _clockWarpMultiplier = nextMult;
            if (completedWarp != null) Events?.Publish(completedWarp);
            return nextMult;
        }

        private static float ComputeLocalSolarHour(float globalTimeOfDay, float realX)
        {
            float t = (globalTimeOfDay + (realX / (9000f * 15f))) % 24f;
            if (t < 0f) t += 24f;
            return t;
        }

        private bool UpdateAndCheckTavernMorningReady()
        {
            int sleepingTavernPeers = 0;
            bool anyExplicitTavernFlag = false;
            foreach (var s in _sessionsById.Values)
            {
                if (s.Stage != PeerJoinStage.Playing)
                    continue;
                byte flags = s.SleepPresenceFlags;
                if ((flags & (SleepPresenceMsg.InBed | SleepPresenceMsg.Wants)) != 0 &&
                    (flags & SleepPresenceMsg.Tavern) != 0)
                {
                    anyExplicitTavernFlag = true;
                    break;
                }
            }

            foreach (var s in _sessionsById.Values)
            {
                if (s.Stage != PeerJoinStage.Playing)
                    continue;
                byte flags = s.SleepPresenceFlags;
                if ((flags & (SleepPresenceMsg.InBed | SleepPresenceMsg.Wants)) == 0)
                    continue;
                if (anyExplicitTavernFlag && (flags & SleepPresenceMsg.Tavern) == 0)
                    continue;

                sleepingTavernPeers++;
                float localTime = ComputeLocalSolarHour(Database.TimeOfDay, s.Routing.RealPos.x);
                bool inMorningBand = (localTime >= 6.84f && localTime <= 7.8f) ||
                                     (flags & SleepPresenceMsg.MorningWindow) != 0;
                double tavernElapsedHours = _warpTavernStartGameHours >= 0.0
                    ? (_warpSleptGameHours - _warpTavernStartGameHours)
                    : _warpSleptGameHours;
                if (inMorningBand && tavernElapsedHours >= 3.3)
                    _warpTavernMorningReachedPeers.Add(s.NetId);
            }

            if (sleepingTavernPeers == 0)
                return false;

            foreach (var s in _sessionsById.Values)
            {
                if (s.Stage != PeerJoinStage.Playing)
                    continue;
                byte flags = s.SleepPresenceFlags;
                if ((flags & (SleepPresenceMsg.InBed | SleepPresenceMsg.Wants)) == 0)
                    continue;
                if (anyExplicitTavernFlag && (flags & SleepPresenceMsg.Tavern) == 0)
                    continue;
                if (!_warpTavernMorningReachedPeers.Contains(s.NetId))
                    return false;
            }
            return true;
        }

        private SailwindCoop.Server.Contracts.SleepWarpCompletedEvent TakeSleepWarpCompletedEvent()
        {
            var completed = new SailwindCoop.Server.Contracts.SleepWarpCompletedEvent
            {
                GameDay = Database.GameDay,
                TimeOfDay = Database.TimeOfDay,
                ElapsedGameHours = _warpSleptGameHours,
                SleepingPlayers = _clockSleepingCount,
            };
            _serverSleepWarpActive = false;
            _warpAllTimeskip = false;
            _warpTavern = false;
            _warpTavernStartGameHours = -1.0;
            _clockWarpMultiplier = 1f;
            _warpSleptGameHours = 0.0;
            _warpTavernMorningReachedPeers.Clear();
            return completed;
        }

        private void CheckServerSleepWarpCompletion(
            long logicNowMs,
            float prevTimeOfDay,
            bool allRested,
            bool allMorningWindow,
            ref bool stateChanged)
        {
            if (!_serverSleepWarpActive)
                return;

            _ = prevTimeOfDay;
            _ = allMorningWindow;
            bool done;
            if (_warpTavern)
            {
                double tavernElapsedHours = _warpTavernStartGameHours >= 0.0
                    ? (_warpSleptGameHours - _warpTavernStartGameHours)
                    : _warpSleptGameHours;
                done = UpdateAndCheckTavernMorningReady() || tavernElapsedHours >= 21.5;
            }
            else if (_warpAllTimeskip)
                done = _warpSleptGameHours >= 4.5;
            else
                done = _warpSleptGameHours >= 4.5 || (allRested && _warpSleptGameHours > 0.2);

            if (!done)
                return;

            string reason = _warpTavern ? "morning" : (allRested ? "crew rested" : "slept long enough");
            var completedWarp = TakeSleepWarpCompletedEvent();
            _clockSleepingCount = 0;
            _sleepWarpCooldownUntilLogicMs = logicNowMs + 1500L;
            stateChanged = true;

            foreach (var s in _sessionsById.Values)
            {
                if (s.Stage != PeerJoinStage.Playing)
                    continue;
                if ((s.SleepPresenceFlags & (SleepPresenceMsg.InBed | SleepPresenceMsg.Wants)) != 0)
                {
                    s.SleepPresenceFlags = 0;
                    if (s.PlayerId != Guid.Empty && Database.Players.TryGetValue(s.PlayerId, out PlayerRecord spr) && spr != null)
                        spr.IsSleeping = false;
                    _transport.SendToPeer(s.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new GameplayNoticeMsg
                    {
                        Kind = GameplayNoticeKind.SleepEnded,
                        ActorNetId = 0u,
                        Detail = reason,
                    });
                }
            }
            Events?.Publish(completedWarp);
        }

        private WorldClockStateMsg BuildWorldClockStateMsg(long logicNowMs) => new WorldClockStateMsg
        {
            ServerLogicClockMs = Math.Max(0L, logicNowMs),
            GameDay = Math.Max(0, Database.GameDay),
            GlobalTimeOfDay = Math.Max(0f, Math.Min(23.9999f, Database.TimeOfDay)),
            TimeScale = _clockWarpMultiplier,
            WarpActive = _serverSleepWarpActive,
            SleepingCount = _clockSleepingCount,
            EligibleCount = _clockEligibleCount,
            AfkCount = _clockAfkCount,
        };

        private void SendWorldClockStateToSession(WorldClientSession session, long logicNowMs)
        {
            if (session == null || session.Stage != PeerJoinStage.Playing)
                return;
            _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered,
                BuildWorldClockStateMsg(logicNowMs));
        }

        private void BroadcastWorldClockState(long logicNowMs)
        {
            WorldClockStateMsg msg = BuildWorldClockStateMsg(logicNowMs);
            foreach (var s in _sessionsById.Values)
            {
                if (s.Stage == PeerJoinStage.Playing)
                    _transport.SendToPeer(s.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, msg);
            }
        }
    }
}
