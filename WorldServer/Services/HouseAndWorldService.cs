using System;
using System.Collections.Generic;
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
                _host.HandleHouseDoorExternal(ctx.Session, (HouseDoorMsg)ctx.Message));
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
                _host.HandleForageTakenExternal(ctx.Session, (ForageTakenMsg)ctx.Message));
            dispatcher.RegisterDecoded(MsgType.SleepPresence, (in PacketDispatchContext ctx) =>
                _host.HandleSleepPresenceExternal(ctx.Session, (SleepPresenceMsg)ctx.Message, ctx.LogicNowMs));
            dispatcher.RegisterDecoded(MsgType.SleepRequest, (in PacketDispatchContext ctx) =>
                _host.HandleOnsenSleepRequestExternal(ctx.Session, (SleepRequestMsg)ctx.Message));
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
            _host.Database.TimeOfDay = wrapped;
            if (gameDay.HasValue && gameDay.Value >= 1)
                _host.Database.GameDay = gameDay.Value;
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
