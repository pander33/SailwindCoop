using System;
using System.Collections.Generic;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    /// <summary>
    /// Domain service owning crews, player social state, dice requests, and player pose/avatar/social packet handlers.
    /// </summary>
    public sealed class CrewDomainService : IServerPacketRegistrar
    {
        private readonly WorldServerHost _host;

        public CrewDomainService(WorldServerHost host)
        {
            _host = host ?? throw new ArgumentNullException(nameof(host));
        }

        public void RegisterHandlers(PacketDispatcher dispatcher)
        {
            if (dispatcher == null) return;
            dispatcher.RegisterDecoded(MsgType.CrewActionRequest, (in PacketDispatchContext ctx) =>
                _host.HandleCrewActionRequestExternal(ctx.Session, (CrewActionRequestMsg)ctx.Message, ctx.LogicNowMs, ctx.WallNowMs));
            dispatcher.RegisterDecoded(MsgType.PlayerCharacterState, (in PacketDispatchContext ctx) =>
                _host.HandlePlayerCharacterStateExternal(ctx.Session, (PlayerCharacterStateMsg)ctx.Message, ctx.LogicNowMs, ctx.WallNowMs));
            dispatcher.RegisterDecoded(MsgType.PlayerState, (in PacketDispatchContext ctx) =>
                _host.HandlePlayerStateExternal(ctx.Session, (PlayerStateMsg)ctx.Message, ctx.Method));
            dispatcher.RegisterDecoded(MsgType.BeltState, (in PacketDispatchContext ctx) =>
                _host.HandleBeltStateExternal(ctx.Session, (BeltStateMsg)ctx.Message, ctx.Method));
            dispatcher.RegisterDecoded(MsgType.PlayerSound, (in PacketDispatchContext ctx) =>
                _host.HandlePlayerSoundExternal(ctx.Session, (PlayerSoundMsg)ctx.Message, ctx.Method));
            dispatcher.RegisterDecoded(MsgType.ChartCursor, (in PacketDispatchContext ctx) =>
                _host.HandleChartCursorExternal(ctx.Session, (ChartCursorMsg)ctx.Message, ctx.Method));
            dispatcher.RegisterDecoded(MsgType.CrewNote, (in PacketDispatchContext ctx) =>
                _host.HandleCrewNoteExternal(ctx.Session, (CrewNoteMsg)ctx.Message, ctx.Method));
            dispatcher.RegisterDecoded(MsgType.AvatarChange, (in PacketDispatchContext ctx) =>
                _host.HandleAvatarChangeExternal(ctx.Session, (AvatarChangeMsg)ctx.Message));
            dispatcher.RegisterDecoded(MsgType.DiceRequest, (in PacketDispatchContext ctx) =>
                _host.HandleDiceRequestExternal(ctx.Session, (DiceRequestMsg)ctx.Message, ctx.WallNowMs));
        }

        public bool TryGetCrew(Guid crewId, out CrewRecord crew)
        {
            lock (_host.WalTx.SyncRoot)
                return _host.Database.Crews.TryGetValue(crewId, out crew) && crew != null;
        }

        public bool TryGetPlayer(Guid playerId, out PlayerRecord player)
        {
            lock (_host.WalTx.SyncRoot)
                return _host.Database.Players.TryGetValue(playerId, out player) && player != null;
        }

        public bool TryGetPlayerCrew(Guid playerId, out CrewRecord crew)
        {
            lock (_host.WalTx.SyncRoot)
            {
                if (_host.Database.Players.TryGetValue(playerId, out PlayerRecord pr) &&
                    pr != null && pr.CrewId != Guid.Empty &&
                    _host.Database.Crews.TryGetValue(pr.CrewId, out crew) && crew != null)
                {
                    return true;
                }
                crew = null;
                return false;
            }
        }

        public IReadOnlyList<CrewRecord> GetAllCrewsSnapshot()
        {
            lock (_host.WalTx.SyncRoot)
            {
                var list = new List<CrewRecord>(_host.Database.Crews.Count);
                foreach (CrewRecord c in _host.Database.Crews.Values)
                {
                    if (c != null) list.Add(c);
                }
                return list;
            }
        }
    }
}
