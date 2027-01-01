#if EMBEDDED_HOST
using System;
using System.Reflection;
using System.Runtime.InteropServices;
using Steamworks;
using Steamworks.Data;

namespace SailwindCoop.Net
{
    internal static partial class RelaySockets
    {
        // Replaced by the offline checks. Returns null when Steam is not available.
        internal static Func<IRelaySockets> Open = FacepunchRelaySockets.TryOpen;
    }

    // Thin adapter over the pinned Facepunch build. It starts no Steam client and pumps no callbacks.
    // The public socket managers are not used, because in this build:
    // - ConnectionInfo.Identity returns the network address, never the Steam account;
    // - CreateRelaySocket and ConnectRelay lose native handles when Steam refuses the socket;
    // - SocketManager accepts every caller by itself, and Receive(n) recurses while a batch is full.
    internal sealed class FacepunchRelaySockets : IRelaySockets
    {
        private const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic |
            BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;
        private const int Batch = EmbeddedRelayAdapter.BatchPerRoute;

        private delegate int ReceiveBatch(Connection connection, IntPtr pointers, int max);
        private delegate bool ReadInfo(Connection connection, ref ConnectionInfo info);
        private delegate bool SetUserData(Connection connection, long stamp);

        // The wrapper's own reader copies a message, calls OnMessage and always releases the native
        // record. It needs only the pointer, so this manager owns no connection and is never registered.
        private sealed class Reader : ConnectionManager
        {
            internal RelayDatagram Sink;
            public override void OnMessage(IntPtr data, int size, long messageNum, long recvTime, int channel) =>
                Sink?.Invoke(data, size);
        }

        // Members that the wrapper does not publish. Another build may change the unmanaged layout or the
        // release rule, so only the audited build is accepted.
        private static class Wrapper
        {
            internal static readonly Func<object> Current;
            internal static readonly MethodInfo Listen, Dial, Receive, Info, SetData, Dispatch;
            internal static readonly FieldInfo Identity, Stamp, Socket;
            internal static readonly Type Option;
            internal static readonly int StampOffset;

            static Wrapper()
            {
                var assembly = typeof(SteamNetworkingSockets).Assembly;
                if (IntPtr.Size != 8 ||
                    assembly.ManifestModule.ModuleVersionId != new Guid("a941ca4b-578f-4bce-98b0-740e49a9c210"))
                    throw new NotSupportedException("this Facepunch.Steamworks build is not supported");
                var api = assembly.GetType("Steamworks.ISteamNetworkingSockets", true);
                Current = (Func<object>)Delegate.CreateDelegate(typeof(Func<object>),
                    typeof(SteamNetworkingSockets).GetProperty("Internal", Any).GetGetMethod(true));
                Listen = Method(api, "CreateListenSocketP2P");
                Dial = Method(api, "ConnectP2P");
                Receive = Method(api, "ReceiveMessagesOnConnection");
                Info = Method(api, "GetConnectionInfo");
                SetData = Method(api, "SetConnectionUserData");
                Dispatch = Method(typeof(ConnectionManager), "ReceiveMessage");
                Identity = Field("identity", typeof(NetIdentity));
                Stamp = Field("userData", typeof(long));
                Socket = Field("listenSocket", typeof(Socket));
                Option = assembly.GetType("Steamworks.Data.NetKeyValue", true);
                StampOffset = Marshal.OffsetOf(assembly.GetType("Steamworks.Data.NetMsg", true), "ConnectionUserData").ToInt32();
            }

            private static MethodInfo Method(Type type, string name) =>
                type.GetMethod(name, Any) ?? throw new MissingMethodException(type.Name, name);

            private static FieldInfo Field(string name, Type type)
            {
                var field = typeof(ConnectionInfo).GetField(name, Any);
                return field?.FieldType == type ? field : throw new MissingFieldException(nameof(ConnectionInfo), name);
            }
        }

        private readonly object _sockets;
        private readonly ReceiveBatch _receive;
        private readonly ReadInfo _info;
        private readonly SetUserData _setData;
        private readonly Reader _reader = new Reader();
        private readonly Action<IntPtr> _dispatch;
        private readonly Action<Connection, ConnectionInfo> _changed;
        private Action<uint> _hint;
        private IntPtr _batch;
        private bool _reading, _disposed;

        private FacepunchRelaySockets()
        {
            _sockets = Wrapper.Current() ?? throw new InvalidOperationException("Steam networking is not running");
            _receive = (ReceiveBatch)Delegate.CreateDelegate(typeof(ReceiveBatch), _sockets, Wrapper.Receive);
            _info = (ReadInfo)Delegate.CreateDelegate(typeof(ReadInfo), _sockets, Wrapper.Info);
            _setData = (SetUserData)Delegate.CreateDelegate(typeof(SetUserData), _sockets, Wrapper.SetData);
            _dispatch = (Action<IntPtr>)Delegate.CreateDelegate(typeof(Action<IntPtr>), _reader, Wrapper.Dispatch);
            _changed = OnConnectionStatusChanged;
            _batch = Marshal.AllocHGlobal(Batch * IntPtr.Size);
        }

        internal static IRelaySockets TryOpen()
        {
            if (!SteamLink.IsInviteAvailable) return null;
            try
            {
                var opened = new FacepunchRelaySockets();
                // Only warms up the route to the Relay network. The connection itself does not depend on it.
                try { SteamNetworkingUtils.InitRelayNetworkAccess(); } catch (Exception) { }
                return opened;
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[Steam] Relay is unavailable: " + (e.InnerException ?? e).Message);
                return null;
            }
        }

        public bool Alive => !_disposed && ReferenceEquals(_sockets, Wrapper.Current());
        public ulong Account => Alive && SteamLink.IsInviteAvailable ? SteamLink.MyId : 0UL;
        public bool IsFriend(ulong account) => Alive && SteamLink.IsCurrentFriend(account);

        public uint Listen(int virtualPort, Action<uint> hint)
        {
            if (!Alive || _hint != null || hint == null) return 0;
            // Subscribe first: a caller may knock before CreateListenSocketP2P returns.
            _hint = hint;
            SteamNetworkingSockets.OnConnectionStatusChanged += _changed;
            return (uint)(Socket)Wrapper.Listen.Invoke(_sockets,
                new object[] { virtualPort, 0, Array.CreateInstance(Wrapper.Option, 0) });
        }

        public uint Dial(ulong account, int virtualPort)
        {
            if (!Alive || account == 0) return 0;
            NetIdentity remote = (SteamId)account;
            return ((Connection)Wrapper.Dial.Invoke(_sockets,
                new object[] { remote, virtualPort, 0, Array.CreateInstance(Wrapper.Option, 0) })).Id;
        }

        // The wrapper raises this event from its callback pump for every connection in the process.
        // An exception here would stop the rest of that pump.
        private void OnConnectionStatusChanged(Connection connection, ConnectionInfo info)
        {
            try { _hint?.Invoke(connection.Id); } catch (Exception) { }
        }

        public bool TryInfo(uint connection, out RelayLinkInfo info)
        {
            info = default;
            var native = default(ConnectionInfo);
            if (connection == 0 || !Alive || !_info(connection, ref native)) return false;
            object boxed = native;
            var remote = (NetIdentity)Wrapper.Identity.GetValue(boxed);
            FacepunchRelayDatagrams.TryAccount(remote, out info.Account);
            info.Listen = (Socket)Wrapper.Socket.GetValue(boxed);
            info.Stamp = (long)Wrapper.Stamp.GetValue(boxed);
            switch (native.State)
            {
                case ConnectionState.Connecting:
                case ConnectionState.FindingRoute: info.Link = RelayLink.Connecting; break;
                case ConnectionState.Connected: info.Link = RelayLink.Connected; break;
                default: info.Link = RelayLink.Ended; break;
            }
            return true;
        }

        // Connection.UserData's public setter discards the SDK's boolean. Preserve it: false
        // means the native handle was invalid, not merely that a subsequent info read failed.
        public bool TryStamp(uint connection, long stamp) =>
            connection != 0 && Alive && stamp > 0 && _setData(connection, stamp);

        public bool Accept(uint connection) => Alive && ((Connection)connection).Accept() == Result.OK;

        public EmbeddedRelaySendResult Send(uint connection, byte[] datagram, int length, bool reliable)
        {
            return Alive ? FacepunchRelayDatagrams.Send(connection, datagram, length, reliable) : EmbeddedRelaySendResult.ConnectionLost;
        }

        public int Receive(uint connection, long stamp, RelayDatagram sink)
        {
            if (_reading || !Alive || stamp <= 0 || sink == null) return -1;
            _reading = true;
            try
            {
                int count = _receive(connection, _batch, Batch);
                if (count < 0 || count > Batch) return -1;
                PreviewRelayReadBatch.Drain(count,
                    i => !_disposed && Marshal.ReadInt64(Record(i), Wrapper.StampOffset) == stamp,
                    (i, deliver) => { _reader.Sink = deliver ? sink : null; _dispatch(Record(i)); });
                return count;
            }
            finally
            {
                _reader.Sink = null;
                _reading = false;
                if (_disposed) FreeBatch();
            }
        }

        private IntPtr Record(int index) => Marshal.ReadIntPtr(_batch, index * IntPtr.Size);

        // Linger: reliable data that was just sent still leaves before Steam drops the connection.
        public void Close(uint connection)
        {
            if (connection != 0 && Alive) ((Connection)connection).Close(true, 0, "Co-op connection closed");
        }

        public void CloseListen(uint socket)
        {
            if (socket != 0 && Alive) ((Socket)socket).Close();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (_hint != null) SteamNetworkingSockets.OnConnectionStatusChanged -= _changed;
            _hint = null;
            if (!_reading) FreeBatch(); // Otherwise the running batch frees it after the last release.
        }

        private void FreeBatch()
        {
            var batch = _batch;
            _batch = IntPtr.Zero;
            if (batch != IntPtr.Zero) Marshal.FreeHGlobal(batch);
        }
    }
}
#endif
