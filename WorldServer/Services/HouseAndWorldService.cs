using System;
using System.Collections.Generic;
using LiteNetLib;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    /// <summary>
    /// Domain service owning exclusive houses, doors, and owned property queries.
    /// </summary>
    public sealed class HouseDomainService : IServerPacketRegistrar
    {
        private readonly WorldServerHost _host;

        public HouseDomainService(WorldServerHost host)
        {
            _host = host ?? throw new ArgumentNullException(nameof(host));
        }

        public void RegisterHandlers(PacketDispatcher dispatcher)
        {
            if (dispatcher == null) return;
            dispatcher.RegisterDecoded(MsgType.HouseDoor, (in PacketDispatchContext ctx) =>
                HandleHouseDoor(ctx.Session, (HouseDoorMsg)ctx.Message));
        }

        private void HandleHouseDoor(WorldClientSession session, HouseDoorMsg houseDoor)
        {
            if (session.Stage != PeerJoinStage.Playing) return;
            if (houseDoor.BoatIndex != 0)
            {
                if (!_host.Database.TryGetVesselByBoatIndex(houseDoor.BoatIndex, out var vessel) ||
                    vessel.IsStored || vessel.VesselId != houseDoor.VesselId ||
                    houseDoor.Generation < vessel.CabinDoorMinGeneration || houseDoor.Generation > vessel.Generation) return;
                if (houseDoor.Open)
                    (vessel.CabinDoors ??= new HashSet<ushort>()).Add(houseDoor.Door);
                else if (vessel.CabinDoors != null && vessel.CabinDoors.Remove(houseDoor.Door) && vessel.CabinDoors.Count == 0)
                    vessel.CabinDoors = null;
                // A ship can enter another bubble without its viewers changing bubbles. Include
                // the sender so simultaneous clicks converge in server order on every client.
                _host.Sessions.BroadcastToPlaying(PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, houseDoor);
                return;
            }
            _host.HouseDoorStatesInternal[houseDoor.Door] = houseDoor.Open;
            _host.BroadcastWithinBubbleInternal(session, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, houseDoor);
        }

        public IReadOnlyDictionary<ushort, Guid> GetOwnedHousesSnapshot()
        {
            lock (_host.WalTx.SyncRoot)
                return new Dictionary<ushort, Guid>(_host.Database.OwnedHouses);
        }

        public bool TryGetHouseOwner(ushort houseSceneIndex, out Guid ownerCrewId)
        {
            lock (_host.WalTx.SyncRoot)
                return _host.Database.OwnedHouses.TryGetValue(houseSceneIndex, out ownerCrewId) && ownerCrewId != Guid.Empty;
        }
    }

    /// <summary>
    /// Domain service owning world clock, pause control, forage, sleep/onsen, and gameplay notices.
    /// </summary>
    public sealed class WorldEnvironmentDomainService : IServerPacketRegistrar
    {
        private readonly WorldServerHost _host;

        public WorldEnvironmentDomainService(WorldServerHost host)
        {
            _host = host ?? throw new ArgumentNullException(nameof(host));
        }

        public void RegisterHandlers(PacketDispatcher dispatcher)
        {
            if (dispatcher == null) return;
            dispatcher.RegisterDecoded(MsgType.ForageTaken, (in PacketDispatchContext ctx) =>
                HandleForageTaken(ctx.Session, (ForageTakenMsg)ctx.Message));
            dispatcher.RegisterDecoded(MsgType.SleepPresence, (in PacketDispatchContext ctx) =>
                HandleSleepPresence(ctx.Session, (SleepPresenceMsg)ctx.Message, ctx.LogicNowMs));
            dispatcher.RegisterDecoded(MsgType.SleepRequest, (in PacketDispatchContext ctx) =>
                _host.HandleOnsenSleepRequestExternal(ctx.Session, (SleepRequestMsg)ctx.Message));
        }

        private void HandleForageTaken(WorldClientSession session, ForageTakenMsg forageTaken)
        {
            if (session.Stage != PeerJoinStage.Playing || !WorldServerHost.IsFiniteInternal(forageTaken.Cooldown)) return;
            double nowHours = ModStateStore.TotalGameHours(_host.Database.GameDay, _host.Database.TimeOfDay);
            if ((forageTaken.Cooldown > 0f || forageTaken.Cooldown <= -10f) &&
                (_host.ForageRespawnHoursInternal.Count < 8192 || _host.ForageRespawnHoursInternal.ContainsKey(forageTaken.Spawner)))
                _host.ForageRespawnHoursInternal[forageTaken.Spawner] = forageTaken.Cooldown <= -10f
                    ? double.PositiveInfinity
                    : nowHours + forageTaken.Cooldown;
            _host.BroadcastWithinBubbleInternal(session, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, forageTaken);
        }

        private void HandleSleepPresence(WorldClientSession session, SleepPresenceMsg sleepPres, long logicNowMs)
        {
            if (session.Stage != PeerJoinStage.Playing || sleepPres == null) return;
            byte incomingFlags = sleepPres.Flags;
            if (logicNowMs < _host.SleepWarpCooldownUntilLogicMsInternal)
                incomingFlags &= unchecked((byte)~(SleepPresenceMsg.InBed | SleepPresenceMsg.Wants | SleepPresenceMsg.BlackoutReady));
            session.SleepPresenceFlags = incomingFlags;
            session.SleepMaxSupportedRate = sleepPres.MaxSupportedSeaRate;
            session.SleepSustainableRate = sleepPres.SustainableSeaRate;
            session.SleepProximityCapRate = sleepPres.ProximityCapRate;
            session.SleepHazardFlags = sleepPres.HazardFlags;
            session.LastSleepPresenceMs = logicNowMs;
            session.LastSleepTelemetryMs = sleepPres.HasTelemetry ? logicNowMs : 0L;
            if (_host.UpdateServerSleepStateExternal(logicNowMs))
                _host.BroadcastWorldClockExternal(logicNowMs);
        }

        public bool IsPaused => _host.IsPaused;
        public int GameDay => _host.Database.GameDay;
        public float TimeOfDay => _host.Database.TimeOfDay;
        public long ServerTick => _host.Database.ServerTick;

        public void SetPaused(bool paused)
        {
            _host.Scheduler.AssertServerThread(nameof(SetPaused));
            _host.ExecuteAdminCommand(paused ? "pause on" : "pause off");
        }

        public void SetTimeOfDay(float hours, int? gameDay = null)
        {
            _host.Scheduler.AssertServerThread(nameof(SetTimeOfDay));
            if (float.IsNaN(hours) || float.IsInfinity(hours))
                throw new ArgumentOutOfRangeException(nameof(hours));
            float wrapped = hours % 24f;
            if (wrapped < 0f) wrapped += 24f;
            if (gameDay.HasValue && gameDay.Value >= 1 && !_host.CanEditCalendarDay(gameDay.Value))
                throw new InvalidOperationException(WorldServerHost.NativeMarketRewindError);
            // Preserve the existing plugin API semantics, but invalidate any
            // outstanding admin calendar preview before changing the clock.
            _host.RecordExplicitCalendarEdit();
            _host.Database.TimeOfDay = wrapped;
            if (gameDay.HasValue && gameDay.Value >= 1)
            {
                int previousDay = _host.Database.GameDay;
                _host.Database.GameDay = gameDay.Value;
                _host.RefreshClimateCalendar(previousDay);
                _host.AdvanceMissionTimers(previousDay);
                _host.AdvanceCargoStorageAge(previousDay);
            }
            _host.BroadcastWorldClockExternal();
        }

        public void SendNoticeToPlayer(uint targetNetId, GameplayNoticeKind kind, string text)
        {
            _host.Scheduler.AssertServerThread(nameof(SendNoticeToPlayer));
            _host.SendGameplayNoticeExternal(targetNetId, 0u, kind, text);
        }

        public void BroadcastNotice(GameplayNoticeKind kind, string text, uint bubbleId = 0u)
        {
            _host.Scheduler.AssertServerThread(nameof(BroadcastNotice));
            _host.SendGameplayNoticeExternal(0u, bubbleId, kind, text);
        }
    }
}
