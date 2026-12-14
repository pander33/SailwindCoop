using System;
using System.Collections.Generic;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    /// <summary>
    /// Domain service owning bubble clustering, spatial queries, checkpoints, and vessel handovers.
    /// </summary>
    public sealed class BubbleDomainService : IServerPacketRegistrar
    {
        private readonly WorldServerHost _host;

        public BubbleDomainService(WorldServerHost host)
        {
            _host = host ?? throw new ArgumentNullException(nameof(host));
        }

        public void RegisterHandlers(PacketDispatcher dispatcher)
        {
            if (dispatcher == null) return;
            dispatcher.RegisterDecoded(MsgType.BubbleCheckpoint, (in PacketDispatchContext ctx) =>
                _host.HandleBubbleCheckpointExternal(ctx.Session, (BubbleCheckpointMsg)ctx.Message));
            dispatcher.RegisterDecoded(MsgType.GameplayNotice, (in PacketDispatchContext ctx) =>
                _host.HandleGameplayNoticeExternal(ctx.Session, (GameplayNoticeMsg)ctx.Message));
            dispatcher.RegisterDecoded(MsgType.VesselHandoverSnapshot, (in PacketDispatchContext ctx) =>
                _host.HandleVesselHandoverSnapshotExternal(ctx.Session, (VesselHandoverSnapshotMsg)ctx.Message, ctx.LogicNowMs));
            dispatcher.RegisterDecoded(MsgType.VesselHandoverCommit, (in PacketDispatchContext ctx) =>
                _host.HandleVesselHandoverCommitExternal(ctx.Session, (VesselHandoverCommitMsg)ctx.Message));
        }

        public int ActiveBubbleCount => _host.ActiveBubbleCount;

        public ClusterStepResult ForceRecluster()
        {
            _host.Scheduler.AssertServerThread(nameof(ForceRecluster));
            return _host.StepClustering(_host.ClockMs, forceRun: true);
        }
    }

    /// <summary>
    /// Domain service owning player moderation (kick/ban/unban/whitelist/op) and admin envelopes.
    /// </summary>
    public sealed class ModerationDomainService : IServerPacketRegistrar
    {
        private readonly WorldServerHost _host;

        public ModerationDomainService(WorldServerHost host)
        {
            _host = host ?? throw new ArgumentNullException(nameof(host));
        }

        public void RegisterHandlers(PacketDispatcher dispatcher)
        {
            if (dispatcher == null) return;
            dispatcher.RegisterDecoded(MsgType.WorldAdminEnvelope, (in PacketDispatchContext ctx) =>
                _host.HandleAdminEnvelopeExternal(ctx.Session, (WorldAdminEnvelopeMsg)ctx.Message));
        }

        public void KickPeer(uint netId, string reason)
        {
            _host.Scheduler.AssertServerThread(nameof(KickPeer));
            _host.KickPeerExternal(netId, reason);
        }

        public void BanPlayer(Guid playerId, string reason)
        {
            _host.Scheduler.AssertServerThread(nameof(BanPlayer));
            _host.BanPlayerExternal(playerId, reason);
        }

        private static readonly HashSet<string> AllowedModerationCommands = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "kick", "ban", "unban", "banlist", "whitelist", "op", "deop", "players", "status",
        };

        public string ExecuteModerationCommand(string commandLine)
        {
            _host.Scheduler.AssertServerThread(nameof(ExecuteModerationCommand));
            string trimmed = (commandLine ?? "").Trim();
            if (trimmed.Length == 0)
                throw new ArgumentException("Command line must not be empty.", nameof(commandLine));
            int spaceIdx = trimmed.IndexOfAny(new[] { ' ', '\t' });
            string verb = spaceIdx > 0 ? trimmed.Substring(0, spaceIdx) : trimmed;
            if (!AllowedModerationCommands.Contains(verb))
                throw new UnauthorizedAccessException("Moderation permission cannot execute non-moderation command '" + verb + "'.");
            return _host.ExecuteAdminCommand(trimmed);
        }
    }

    /// <summary>
    /// Domain service owning peer authentication, join handshake, template/catch-up flow, and session lifecycle packets.
    /// </summary>
    public sealed class AuthAndJoinService : IServerPacketRegistrar
    {
        private readonly WorldServerHost _host;

        public AuthAndJoinService(WorldServerHost host)
        {
            _host = host ?? throw new ArgumentNullException(nameof(host));
        }

        public void RegisterHandlers(PacketDispatcher dispatcher)
        {
            if (dispatcher == null) return;
            dispatcher.RegisterDecoded(MsgType.HelloExt, (in PacketDispatchContext ctx) =>
                _host.HandleHelloExtExternal(ctx.Session, (HelloExtMsg)ctx.Message, ctx.LogicNowMs, ctx.WallNowMs));
            dispatcher.RegisterDecoded(MsgType.SpawnSelect, (in PacketDispatchContext ctx) =>
                _host.HandleSpawnSelectExternal(ctx.Session, (SpawnSelectMsg)ctx.Message, ctx.LogicNowMs, ctx.WallNowMs));
            dispatcher.RegisterDecoded(MsgType.ClientBootstrapReady, (in PacketDispatchContext ctx) =>
                _host.HandleClientBootstrapReadyExternal(ctx.Session, (ClientBootstrapReadyMsg)ctx.Message, ctx.LogicNowMs));
            dispatcher.RegisterDecoded(MsgType.TemplateRequest, (in PacketDispatchContext ctx) =>
                _host.HandleTemplateRequestExternal(ctx.Session, (TemplateRequestMsg)ctx.Message, ctx.LogicNowMs, ctx.WallNowMs));
            dispatcher.RegisterDecoded(MsgType.CatchUpAck, (in PacketDispatchContext ctx) =>
                _host.HandleCatchUpAckExternal(ctx.Session, (CatchUpAckMsg)ctx.Message, ctx.LogicNowMs));
            dispatcher.RegisterDecoded(MsgType.TimeSync, (in PacketDispatchContext ctx) =>
                _host.HandleTimeSyncExternal(ctx.Session, (TimeSyncMsg)ctx.Message));
#if !THUNDERSTORE
            dispatcher.RegisterDecoded(MsgType.ModFileRequest, (in PacketDispatchContext ctx) =>
                _host.HandleModFileRequestExternal(ctx.Session, (ModFileRequestMsg)ctx.Message, ctx.LogicNowMs));
            dispatcher.RegisterDecoded(MsgType.ModSyncResult, (in PacketDispatchContext ctx) =>
                _host.HandleModSyncResultExternal(ctx.Session, (ModSyncResultMsg)ctx.Message, ctx.LogicNowMs, ctx.WallNowMs));
#endif
            dispatcher.RegisterDecoded(MsgType.Disconnect, (in PacketDispatchContext ctx) =>
                _host.OnPeerDisconnected(ctx.Session.SessionId, "client-disconnect"));
        }

        public int ConnectedPeerCount => _host.Sessions.ConnectedCount;
        public int PlayingCount => _host.Sessions.PlayingCount;

        public bool TryGetSessionByNetId(uint netId, out WorldClientSession session)
            => _host.Sessions.TryGetByNetId(netId, out session);

        public bool TryGetSessionByPlayerId(Guid playerId, out WorldClientSession session)
            => _host.Sessions.TryGetByPlayerId(playerId, out session);

        public bool IsAdmin(Guid playerId, string pubKeyHex = "")
            => _host.Identity.IsAdmin(playerId, pubKeyHex);

        public bool IsBanned(Guid playerId, string pubKeyHex = "")
            => _host.Identity.IsBanned(playerId, pubKeyHex);
    }

    /// <summary>
    /// Domain service owning third-party ModApi packet routing and durable mod state writes.
    /// </summary>
    public sealed class ModPlatformDomainService : IServerPacketRegistrar
    {
        private readonly WorldServerHost _host;

        public ModPlatformDomainService(WorldServerHost host)
        {
            _host = host ?? throw new ArgumentNullException(nameof(host));
        }

        public void RegisterHandlers(PacketDispatcher dispatcher)
        {
            if (dispatcher == null) return;
            dispatcher.RegisterDecoded(MsgType.ModPacketReliable, (in PacketDispatchContext ctx) =>
                _host.HandleModPacketReliableExternal(ctx.Session, (ModPacketReliableMsg)ctx.Message, ctx.LogicNowMs));
            dispatcher.RegisterDecoded(MsgType.ModPacketUnreliable, (in PacketDispatchContext ctx) =>
                _host.HandleModPacketUnreliableExternal(ctx.Session, (ModPacketUnreliableMsg)ctx.Message, ctx.LogicNowMs));
            dispatcher.RegisterDecoded(MsgType.ModStateWrite, (in PacketDispatchContext ctx) =>
                _host.HandleModStateWriteExternal(ctx.Session, (ModStateWriteMsg)ctx.Message, ctx.LogicNowMs, ctx.WallNowMs));
            dispatcher.RegisterDecoded(MsgType.ModStreamChunk, (in PacketDispatchContext ctx) =>
                _host.HandleModStreamChunkExternal(ctx.Session, (ModStreamChunkMsg)ctx.Message, ctx.LogicNowMs));
        }
    }
}
