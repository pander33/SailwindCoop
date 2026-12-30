using System.Diagnostics;
using SailwindCoop.Net;

namespace SailwindCoop.Sync
{
    // Both adapters can hand off the last change during the frame that closes the socket.
    // LiteNetLib removes a message from its queue before writing the datagram.
    internal static class PaintDelivery
    {
        private static long _waitUntil;

        internal static void Send(INetMessage message, ModFeatures feature)
        {
            SessionGateway.SendMod(message, feature);
            NoteQueued(Stopwatch.GetTimestamp());
        }

        private static void NoteQueued(long now) => _waitUntil = now + Stopwatch.Frequency / 4;

        private static bool TakeRecent(long now)
        {
            bool recent = now < _waitUntil;
            Reset();
            return recent;
        }

        internal static bool FlushPendingOutgoing()
        {
            SailCustomizationCompat.FlushRemovedSails();
            BoatColorsCompat.FlushPendingOutgoing();
            return TakeRecent(Stopwatch.GetTimestamp());
        }

        internal static void Reset() => _waitUntil = 0;
    }
}
