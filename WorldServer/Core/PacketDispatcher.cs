using System;
using System.Collections.Generic;
using LiteNetLib;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    public sealed class PacketDispatchContext
    {
        public WorldClientSession Session;
        public byte Channel;
        public DeliveryMethod Method;
        public MsgType Type;
        public INetMessage Message;
        public ArraySegment<byte> RawPayload;
        public long LogicNowMs;
        public long WallNowMs;
    }

    /// <summary>
    /// Table-driven packet dispatcher allowing each domain service to register handlers
    /// by <see cref="MsgType"/> instead of growing a monolithic switch inside WorldServerHost.
    /// </summary>
    public sealed class PacketDispatcher
    {
        private readonly Dictionary<MsgType, Action<PacketDispatchContext>> _rawHandlers = new Dictionary<MsgType, Action<PacketDispatchContext>>();
        private readonly Dictionary<MsgType, Action<PacketDispatchContext>> _decodedHandlers = new Dictionary<MsgType, Action<PacketDispatchContext>>();

        public bool HasRawHandlers => _rawHandlers.Count > 0;
        public bool HasDecodedHandlers => _decodedHandlers.Count > 0;

        public void RegisterRaw(MsgType type, Action<PacketDispatchContext> handler)
        {
            if (handler == null) throw new ArgumentNullException(nameof(handler));
            _rawHandlers[type] = handler;
        }

        public void RegisterDecoded(MsgType type, Action<PacketDispatchContext> handler)
        {
            if (handler == null) throw new ArgumentNullException(nameof(handler));
            _decodedHandlers[type] = handler;
        }

        public bool TryDispatchRaw(PacketDispatchContext ctx)
        {
            if (ctx != null && _rawHandlers.TryGetValue(ctx.Type, out Action<PacketDispatchContext> handler))
            {
                handler(ctx);
                return true;
            }
            return false;
        }

        public bool TryDispatchDecoded(PacketDispatchContext ctx)
        {
            if (ctx != null && _decodedHandlers.TryGetValue(ctx.Type, out Action<PacketDispatchContext> handler))
            {
                handler(ctx);
                return true;
            }
            return false;
        }
    }
}
