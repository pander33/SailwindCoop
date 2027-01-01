#if EMBEDDED_HOST
using System;
using System.Diagnostics;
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
        // A closed peer leaves its last flush (up to 16 batches) behind everything that this side has not
        // read yet, for example while it loaded a scene. Nothing new arrives after the end, so this is
        // only a safety limit.
        internal const int MaxFinalBatches = 256;

        // A numeric SDK handle can be recycled before its old owner sees the status hint.
        internal static bool MatchesStamp(RelayLinkInfo info, uint listen, long stamp) =>
            stamp > 0 && info.Stamp == stamp && info.Listen == listen;

        private static bool SameUnclaimed(RelayLinkInfo current, RelayLinkInfo observed) =>
            observed.Stamp <= 0 && current.Stamp == observed.Stamp && current.Listen == observed.Listen &&
            current.Account == observed.Account;

        internal static bool StillUnclaimed(IRelaySockets sockets, uint handle, RelayLinkInfo observed) =>
            sockets.Alive && handle != 0 && sockets.TryInfo(handle, out var current) && SameUnclaimed(current, observed);

        // The native API closes a bare handle, not a stamp. Read the actual ownership immediately
        // before closing, including on teardown before Poll has observed the end. On a failed
        // stamp attempt the original unclaimed observation is the only alternate proof.
        internal static void CloseOwned(IRelaySockets sockets, uint handle, uint listen, long stamp,
            RelayLinkInfo? unclaimed = null)
        {
            if (handle == 0 || !sockets.Alive || !sockets.TryInfo(handle, out var current)) return;
            if (MatchesStamp(current, listen, stamp) || (unclaimed.HasValue && unclaimed.Value.Listen == listen &&
                SameUnclaimed(current, unclaimed.Value))) sockets.Close(handle);
        }

        private static long _stamp;
        // Never reused in this process, so a recycled native number cannot match an older owner.
        internal static long NextStamp() => Interlocked.Increment(ref _stamp);

        // Steam sends the last data of a closed connection from its own thread. Closing the listen
        // socket or the Steam client stops that, so the game gives it this long before it exits.
        private const int LastDataMs = 250;
        private static Stopwatch _lastData;
        internal static void NoteLastData() => _lastData = Stopwatch.StartNew();
        internal static void WaitForLastData()
        {
            var since = _lastData;
            _lastData = null;
            long left = since == null ? 0 : LastDataMs - since.ElapsedMilliseconds;
            if (left > 0) Thread.Sleep((int)left);
        }
    }
}
#endif
