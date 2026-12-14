using System;
using System.Collections.Generic;
using LiteNetLib;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    /// <summary>
    /// Zero-allocation packet dispatch context passed to post-gate raw and decoded handlers.
    /// </summary>
    public readonly struct PacketDispatchContext
    {
        public readonly WorldClientSession Session;
        public readonly byte Channel;
        public readonly DeliveryMethod Method;
        public readonly MsgType Type;
        public readonly INetMessage Message;
        public readonly ArraySegment<byte> RawPayload;
        public readonly long LogicNowMs;
        public readonly long WallNowMs;

        public PacketDispatchContext(
            WorldClientSession session,
            byte channel,
            DeliveryMethod method,
            MsgType type,
            INetMessage message,
            ArraySegment<byte> rawPayload,
            long logicNowMs,
            long wallNowMs)
        {
            Session = session;
            Channel = channel;
            Method = method;
            Type = type;
            Message = message;
            RawPayload = rawPayload;
            LogicNowMs = logicNowMs;
            WallNowMs = wallNowMs;
        }
    }

    public delegate void PacketDispatchHandler(in PacketDispatchContext ctx);

    /// <summary>
    /// Implemented by server domain services that own one or more post-gate <see cref="MsgType"/> handlers.
    /// </summary>
    public interface IServerPacketRegistrar
    {
        void RegisterHandlers(PacketDispatcher dispatcher);
    }

    /// <summary>
    /// Table-driven post-gate packet dispatcher allowing domain services to register handlers
    /// by <see cref="MsgType"/> strictly AFTER session, CheckingMods, MessageDirection, and
    /// ModFeatures security gates have passed.
    /// </summary>
    public sealed class PacketDispatcher
    {
        private readonly Dictionary<MsgType, PacketDispatchHandler> _rawHandlers = new Dictionary<MsgType, PacketDispatchHandler>();
        private readonly Dictionary<MsgType, PacketDispatchHandler> _decodedHandlers = new Dictionary<MsgType, PacketDispatchHandler>();

        public bool HasRawHandlers => _rawHandlers.Count > 0;
        public bool HasDecodedHandlers => _decodedHandlers.Count > 0;
        public int RawHandlerCount => _rawHandlers.Count;
        public int DecodedHandlerCount => _decodedHandlers.Count;

        public void RegisterRaw(MsgType type, PacketDispatchHandler handler)
            => RegisterPostGateRaw(type, handler);

        public void RegisterPostGateRaw(MsgType type, PacketDispatchHandler handler)
        {
            if (handler == null) throw new ArgumentNullException(nameof(handler));
            _rawHandlers[type] = handler;
        }

        public void RegisterDecoded(MsgType type, PacketDispatchHandler handler)
        {
            if (handler == null) throw new ArgumentNullException(nameof(handler));
            _decodedHandlers[type] = handler;
        }

        public void RegisterAll(IServerPacketRegistrar registrar)
        {
            if (registrar == null) throw new ArgumentNullException(nameof(registrar));
            registrar.RegisterHandlers(this);
        }

        public bool IsRawRegistered(MsgType type) => _rawHandlers.ContainsKey(type);
        public bool IsDecodedRegistered(MsgType type) => _decodedHandlers.ContainsKey(type);

        public bool TryDispatchRaw(in PacketDispatchContext ctx)
        {
            if (_rawHandlers.TryGetValue(ctx.Type, out PacketDispatchHandler handler))
            {
                handler(in ctx);
                return true;
            }
            return false;
        }

        public bool TryDispatchDecoded(in PacketDispatchContext ctx)
        {
            if (_decodedHandlers.TryGetValue(ctx.Type, out PacketDispatchHandler handler))
            {
                handler(in ctx);
                return true;
            }
            return false;
        }
    }
}
