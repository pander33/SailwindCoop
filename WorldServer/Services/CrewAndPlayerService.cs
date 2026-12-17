using System;
using System.Collections.Generic;
using LiteNetLib;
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
                HandlePlayerState(ctx.Session, (PlayerStateMsg)ctx.Message, ctx.Method));
            dispatcher.RegisterDecoded(MsgType.BeltState, (in PacketDispatchContext ctx) =>
                HandleBeltState(ctx.Session, (BeltStateMsg)ctx.Message, ctx.Method));
            dispatcher.RegisterDecoded(MsgType.PlayerSound, (in PacketDispatchContext ctx) =>
                HandlePlayerSound(ctx.Session, (PlayerSoundMsg)ctx.Message, ctx.Method));
            dispatcher.RegisterDecoded(MsgType.ChartCursor, (in PacketDispatchContext ctx) =>
                HandleChartCursor(ctx.Session, (ChartCursorMsg)ctx.Message, ctx.Method));
            dispatcher.RegisterDecoded(MsgType.CrewNote, (in PacketDispatchContext ctx) =>
                HandleCrewNote(ctx.Session, (CrewNoteMsg)ctx.Message, ctx.Method));
            dispatcher.RegisterDecoded(MsgType.AvatarChange, (in PacketDispatchContext ctx) =>
                HandleAvatarChange(ctx.Session, (AvatarChangeMsg)ctx.Message));
            dispatcher.RegisterDecoded(MsgType.DiceRequest, (in PacketDispatchContext ctx) =>
                _host.HandleDiceRequestExternal(ctx.Session, (DiceRequestMsg)ctx.Message, ctx.WallNowMs));
        }

        private void HandlePlayerState(WorldClientSession session, PlayerStateMsg pState, DeliveryMethod method)
        {
            if (session.Stage != PeerJoinStage.Playing) return;
            if (!WorldServerHost.IsFiniteInternal(pState.Pos) ||
                !WorldServerHost.IsFiniteInternal(pState.Rot) ||
                !WorldServerHost.IsFiniteInternal(pState.Vel))
                return;
            if (pState.Frame == CoordFrame.Boat &&
                (!_host.Database.TryGetVesselByBoatIndex(pState.BoatIndex, out var support) || support.IsStored))
                return;
            pState.NetId = session.NetId;
            bool joining = session.PendingTeleportVesselId != Guid.Empty;
            ushort destination = session.PendingTeleportTargetBoatIndex;
            bool accepted = _host.UpdatePlayerPoseFromStateExternal(session, pState);
            if (session.NativeRescue != null && !accepted) return;
            // Do not show origin or staging frames to the destination bubble.
            if (joining && (session.PendingTeleportVesselId != Guid.Empty ||
                pState.Frame != CoordFrame.Boat || pState.BoatIndex != destination ||
                session.AboardBoatIndex != destination))
                return;
            _host.BroadcastWithinBubbleInternal(session, PeerExt.InteractiveChannel, method, pState);
        }

        private void HandleBeltState(WorldClientSession session, BeltStateMsg beltState, DeliveryMethod method)
        {
            if (session.Stage != PeerJoinStage.Playing) return;
            beltState.NetId = session.NetId;
            _host.BroadcastWithinBubbleInternal(session, PeerExt.InteractiveChannel, method, beltState);
        }

        private void HandlePlayerSound(WorldClientSession session, PlayerSoundMsg pSound, DeliveryMethod method)
        {
            if (session.Stage != PeerJoinStage.Playing) return;
            pSound.ActorNetId = session.NetId;
            _host.BroadcastWithinBubbleInternal(session, PeerExt.InteractiveChannel, method, pSound);
        }

        private void HandleChartCursor(WorldClientSession session, ChartCursorMsg chartCursor, DeliveryMethod method)
        {
            if (session.Stage != PeerJoinStage.Playing) return;
            if (!WorldServerHost.IsFiniteInternal(chartCursor.X) || !WorldServerHost.IsFiniteInternal(chartCursor.Y) ||
                !WorldServerHost.IsFiniteInternal(chartCursor.StartX) || !WorldServerHost.IsFiniteInternal(chartCursor.StartY))
                return;
            chartCursor.ActorNetId = session.NetId;
            _host.BroadcastWithinBubbleInternal(session, PeerExt.InteractiveChannel, method, chartCursor);
        }

        private void HandleCrewNote(WorldClientSession session, CrewNoteMsg crewNote, DeliveryMethod method)
        {
            if (session.Stage != PeerJoinStage.Playing) return;
            crewNote.Actor = session.NetId;
            _host.BroadcastWithinBubbleInternal(session, PeerExt.InteractiveChannel, method, crewNote);
        }

        private void HandleAvatarChange(WorldClientSession session, AvatarChangeMsg avatarChange)
        {
            if (session.Stage != PeerJoinStage.Playing) return;
            string bundle = avatarChange.BundleFile ?? "";
            if (bundle.Length > BubbleWire.MaxAvatarChars) bundle = "npc:auto";
            avatarChange.BundleFile = bundle;
            avatarChange.NetId = session.NetId;
            if (_host.Database.Players.TryGetValue(session.PlayerId, out PlayerRecord avatarPr))
                avatarPr.Avatar = bundle;
            _host.BroadcastWithinBubbleInternal(session, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, avatarChange);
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
