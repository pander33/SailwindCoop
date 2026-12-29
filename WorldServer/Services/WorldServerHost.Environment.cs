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
                    s.ClearSleepPresence();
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
            SleepWarpMode prevMode = _clockWarpMode;
            float nextMult = 1f;
            SleepWarpMode nextMode = SleepWarpMode.None;
            bool eligibleAllSleeping = Config.AllowAllOnlineSleepFastForward &&
                                       !_paused &&
                                       eligibleCount > 0 &&
                                       sleepingCount > 0 &&
                                       sleepingCount >= eligibleCount;

            float cfgMaxSea = float.IsNaN(Config.MaxSeaSleepRate) || float.IsInfinity(Config.MaxSeaSleepRate)
                ? WorldClockRates.DefaultMaxSeaSleep
                : Math.Max(1f, Math.Min(WorldClockRates.HardMaxSeaSleep, Config.MaxSeaSleepRate));
            float maxAllowedWarpMult = allTimeskip ? WorldClockRates.TimeskipSleep : cfgMaxSea;
            if (eligibleAllSleeping && Events != null && Events.HasSubscribers<SailwindCoop.Server.Contracts.SleepWarpValidatingEvent>())
            {
                var warpEvt = new SailwindCoop.Server.Contracts.SleepWarpValidatingEvent
                {
                    SleepingCount = (byte)Math.Min(255, sleepingCount),
                    EligibleCount = (byte)Math.Min(255, eligibleCount),
                    AfkCount = (byte)Math.Min(255, afkCount),
                    IsTavernWarp = anyTavernOrHouse && allTimeskip,
                    // Preserve the published v1 sea/timeskip discriminator independently of the adaptive ceiling.
                    // A legacy plugin may deny a 4x sea request or explicitly lower MaxAllowedMultiplier to 4x.
                    RequestedMultiplier = allTimeskip ? WorldClockRates.TimeskipSleep : WorldClockRates.SeaSleep,
                    MaxAllowedMultiplier = maxAllowedWarpMult,
                };
                Events.Publish(warpEvt);
                if (warpEvt.Verdict.IsDenied)
                {
                    eligibleAllSleeping = false;
                }
                else if (!float.IsNaN(warpEvt.MaxAllowedMultiplier) && !float.IsInfinity(warpEvt.MaxAllowedMultiplier) &&
                         warpEvt.MaxAllowedMultiplier >= 1f && warpEvt.MaxAllowedMultiplier < maxAllowedWarpMult)
                {
                    maxAllowedWarpMult = warpEvt.MaxAllowedMultiplier;
                }
            }
            float effectiveMax = allTimeskip
                ? maxAllowedWarpMult
                : WorldClockRates.QuantizeSeaStep(maxAllowedWarpMult);
            if (effectiveMax <= 1.001f)
                eligibleAllSleeping = false;

            SailwindCoop.Server.Contracts.SleepWarpCompletedEvent completedWarp = null;
            if (!eligibleAllSleeping)
            {
                if (_serverSleepWarpActive)
                {
                    LogSleepWarpEnded("interrupted", logicNowMs);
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
                        _sleepClockPacer.Reset();
                        _sleepWarpStartedMs = logicNowMs;
                        _sleepWarpLastLoggedRate = 1f;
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

                    if (allTimeskip)
                    {
                        nextMode = SleepWarpMode.Timeskip;
                        nextMult = maxAllowedWarpMult;
                        _sleepClockPacer.Reset();
                    }
                    else if (Handovers != null && Handovers.HasLiveLeaderHandover)
                    {
                        // Hold at 1x while a live vessel handover is in flight; pacer re-ramps after commit.
                        // Advertise WarpMode=None on the wire so clients restore Crest/visuals during handover.
                        nextMode = SleepWarpMode.None;
                        nextMult = 1f;
                        _sleepClockPacer.Reset();
                    }
                    else
                    {
                        var seaLeaders = CollectActiveSeaLeaders(logicNowMs, out bool allFollowersBlackoutReady);
                        nextMult = _sleepClockPacer.Evaluate(
                            logicNowMs,
                            Config.EnableAdaptiveSleepPacing,
                            cfgMaxSea,
                            Config.MinSeaSleepRate,
                            maxAllowedWarpMult,
                            seaLeaders,
                            allFollowersBlackoutReady);
                        nextMode = nextMult > 1.001f ? SleepWarpMode.SeaPhysics : SleepWarpMode.None;
                    }

                    if (!prevWarp)
                    {
                        EmitLog(string.Format(CultureInfo.InvariantCulture,
                            "[SleepWarp] start mode={0} rate={1:0.##}x sleeping={2}/{3} afk={4}",
                            nextMode, nextMult, sleepingCount, eligibleCount, afkCount));
                        _sleepWarpLastLoggedRate = nextMult;
                    }
                    else if (Math.Abs(nextMult - _sleepWarpLastLoggedRate) > 0.01f || prevMode != nextMode)
                    {
                        EmitLog(string.Format(CultureInfo.InvariantCulture,
                            "[SleepWarp] mode={0} rate {1:0.##}x -> {2:0.##}x (safety={3:0.##}x perf={4:0.##}x)",
                            nextMode, _sleepWarpLastLoggedRate, nextMult, _sleepClockPacer.LastSafetyCap, _sleepClockPacer.LastPerfCap));
                        _sleepWarpLastLoggedRate = nextMult;
                    }
                }
            }

            byte nextSleepingByte = (byte)Math.Min(255, sleepingCount);
            byte nextEligibleByte = (byte)Math.Min(255, eligibleCount);
            byte nextAfkByte = (byte)Math.Min(255, afkCount);
            SleepWarpMode effectiveMode = _serverSleepWarpActive ? nextMode : SleepWarpMode.None;
            if (_clockSleepingCount != nextSleepingByte ||
                _clockEligibleCount != nextEligibleByte ||
                _clockAfkCount != nextAfkByte ||
                prevWarp != _serverSleepWarpActive ||
                prevMode != effectiveMode ||
                Math.Abs(_clockWarpMultiplier - nextMult) > 0.01f)
            {
                stateChanged = true;
            }

            _clockSleepingCount = nextSleepingByte;
            _clockEligibleCount = nextEligibleByte;
            _clockAfkCount = nextAfkByte;
            _clockWarpMultiplier = nextMult;
            _clockWarpMode = effectiveMode;
            if (completedWarp != null) Events?.Publish(completedWarp);
            return nextMult;
        }

        private List<SleepBubbleLeaderSample> CollectActiveSeaLeaders(long logicNowMs, out bool allFollowersBlackoutReady)
        {
            var result = new List<SleepBubbleLeaderSample>();
            allFollowersBlackoutReady = true;
            foreach (var s in _sessionsById.Values)
            {
                if (s.Stage != PeerJoinStage.Playing) continue;
                bool isSyntheticUnclustered = s.Routing.BubbleId == 0u && s.SleepMaxSupportedRate > 0;
                bool isLeader = s.Routing.IsBubbleLeader || isSyntheticUnclustered;
                bool timeskip = (s.SleepPresenceFlags & SleepPresenceMsg.Timeskip) != 0;

                if (!isLeader)
                {
                    // Sleeping followers in active sea bubbles hold fadeCap at 4x until their fade completes,
                    // without ever contributing zeroed leader rates.
                    bool sleeping = (s.SleepPresenceFlags & (SleepPresenceMsg.InBed | SleepPresenceMsg.Wants)) != 0;
                    if (sleeping && !timeskip && (s.SleepPresenceFlags & SleepPresenceMsg.BlackoutReady) == 0)
                        allFollowersBlackoutReady = false;
                    continue;
                }

                // A moored/ashore Timeskip bubble does not throttle sea bubbles unless it simulates an unmoored hull.
                if (timeskip && !BubbleHasUnmooredSimulatedVessel(s.Routing.BubbleId))
                    continue;

                bool fresh = s.LastSleepTelemetryMs > 0L &&
                             logicNowMs - s.LastSleepTelemetryMs <= SleepClockPacer.TelemetryFreshMs;
                bool blackoutReady = (s.SleepPresenceFlags & SleepPresenceMsg.BlackoutReady) != 0;
                result.Add(new SleepBubbleLeaderSample(
                    s.SleepMaxSupportedRate,
                    s.SleepSustainableRate,
                    s.SleepProximityCapRate,
                    blackoutReady,
                    fresh,
                    s.SleepHazardFlags));
            }
            return result;
        }

        private bool BubbleHasUnmooredSimulatedVessel(uint bubbleId)
        {
            if (bubbleId == 0u || Database?.Vessels == null) return false;
            foreach (var v in Database.Vessels.Values)
            {
                if (v == null || v.SimState != VesselSimState.Simulated ||
                    v.AssignedBubbleId != bubbleId || v.IsStored || v.NeedsInitialDockMooring)
                    continue;
                if (!HasActiveMooring(v))
                    return true;
            }
            return false;
        }

        private static bool HasActiveMooring(VesselRecord v)
        {
            if (v.Moorings == null) return false;
            for (int i = 0; i < v.Moorings.Count; i++)
                if (v.Moorings[i] != null && v.Moorings[i].IsActive) return true;
            return false;
        }

        private void LogSleepWarpEnded(string reason, long logicNowMs)
        {
            double realSec = Math.Max(0.0, (logicNowMs - _sleepWarpStartedMs) / 1000.0);
            double avgRate = realSec > 0.05 ? (_warpSleptGameHours * WorldClockRates.SecondsPerGameHour) / realSec : _clockWarpMultiplier;
            EmitLog(string.Format(CultureInfo.InvariantCulture,
                "[SleepWarp] end mode={0} reason=\"{1}\" slept={2:F2}h real={3:F1}s avgRate={4:F1}x",
                _clockWarpMode, reason ?? "", _warpSleptGameHours, realSec, avgRate));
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
            _clockWarpMode = SleepWarpMode.None;
            _sleepClockPacer.Reset();
            _sleepWarpLastLoggedRate = 1f;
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
            LogSleepWarpEnded(reason, logicNowMs);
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
                    s.ClearSleepPresence();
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

        private WorldClockStateMsg BuildWorldClockStateMsg(long logicNowMs)
        {
            // Keep WarpActive=_serverSleepWarpActive during a 1x handover hold so SleepSync stays in shared-warp
            // mode (no rested wake flash / PersonalWarp 4x switch), while setting WarpMode=None & TimeScale=1f
            // so clients drop physics to 1x and restore Crest/visuals during the handover.
            bool activeMode = _serverSleepWarpActive && _clockWarpMode != SleepWarpMode.None && _clockWarpMultiplier > 1.001f;
            return new WorldClockStateMsg
            {
                ServerLogicClockMs = Math.Max(0L, logicNowMs),
                GameDay = Math.Max(0, Database.GameDay),
                GlobalTimeOfDay = Math.Max(0f, Math.Min(23.9999f, Database.TimeOfDay)),
                TimeScale = activeMode ? _clockWarpMultiplier : 1f,
                WarpActive = _serverSleepWarpActive,
                SleepingCount = _clockSleepingCount,
                EligibleCount = _clockEligibleCount,
                AfkCount = _clockAfkCount,
                WarpMode = activeMode ? _clockWarpMode : SleepWarpMode.None,
            };
        }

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
