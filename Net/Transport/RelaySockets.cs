#if EMBEDDED_HOST_PREVIEW
using System;
using System.Threading;

namespace SailwindCoop.Net
{
    // Ended still holds a native handle: received data can be read until our own Close.
    internal enum RelayLink { Connecting, Connected, Ended }

    internal struct RelayLinkInfo
    {
        internal RelayLink Link;
        internal ulong Account; // Zero unless Steam names a Steam account.
        internal uint Listen;   // The listen socket that received it. Zero for our own dial.
        internal long Stamp;    // Our value. Not positive until TryStamp.
    }

    internal delegate void RelayDatagram(IntPtr borrowed, int length);

    // The only native surface of the Relay listener and dial. One instance belongs to one listener or
    // one dial. Everything except the hint runs on the main thread. A handle returned or accepted here
    // stays valid until its owner closes it, unless Alive turns false.
    internal interface IRelaySockets : IDisposable
    {
        bool Alive { get; }     // The Steam session that issued the handles still exists.
        ulong Account { get; }  // The signed-in account. Zero while Steam is offline.
        bool IsFriend(ulong account);

        // Zero means that nothing was opened. The hint can arrive on another thread, late, twice or
        // for a foreign connection. It says only "look at this number".
        uint Listen(int virtualPort, Action<uint> hint);
        uint Dial(ulong account, int virtualPort);

        bool TryInfo(uint connection, out RelayLinkInfo info);
        bool TryStamp(uint connection, long stamp);
        bool Accept(uint connection);
        EmbeddedRelaySendResult Send(uint connection, byte[] datagram, int length, bool reliable);
        // One bounded batch. Returns the number of messages taken, or -1 when the connection is gone.
        int Receive(uint connection, long stamp, RelayDatagram sink);
        void Close(uint connection);
        void CloseListen(uint socket);
    }

    internal static partial class RelaySockets
    {
        internal const int VirtualPort = 0;
        // A closed peer may leave more than one batch behind. The bound keeps a noisy peer from staying.
        internal const int MaxFinalBatches = 16;

        private static long _stamp;
        // Never reused in this process, so a recycled native number cannot match an older owner.
        internal static long NextStamp() => Interlocked.Increment(ref _stamp);
    }
}
#endif
