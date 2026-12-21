#if EMBEDDED_OWNER_UNITY_QA
using System.Diagnostics;

namespace SailwindCoop.Runtime
{
    internal sealed partial class EmbeddedQaInheritedObservationEndpoint
    {
        // Unwired: these factories require a separately trusted inherited
        // channel and the actual game's bound main thread. The channel cannot
        // construct the source; it supplies only the expected context.
        internal static bool TryAttachOnOwner(EmbeddedQaInheritedObservationChannel channel, CoopBehaviour owner,
            out EmbeddedQaInheritedObservationEndpoint endpoint)
        {
            endpoint = null;
            var held = ReadHeld(channel);
            return held != null && EmbeddedQaSupervisorObservationSource.TryOpenOnOwner(owner, channel.Context, out var source) &&
                TryOwnProjection(channel, held, source, out endpoint);
        }

        internal static bool TryAttachOnGuest(EmbeddedQaInheritedObservationChannel channel,
            EmbeddedQaGuestObservationSource guest, out EmbeddedQaInheritedObservationEndpoint endpoint)
        {
            endpoint = null;
            var held = ReadHeld(channel);
            return held != null && EmbeddedQaSupervisorObservationSource.TryOpenOnGuest(guest, channel.Context, out var source) &&
                TryOwnProjection(channel, held, source, out endpoint);
        }

        private static bool TryOwnProjection(EmbeddedQaInheritedObservationChannel channel, object held,
            EmbeddedQaSupervisorObservationSource source, out EmbeddedQaInheritedObservationEndpoint endpoint)
        {
            if (TryCreate(channel, held, source, Stopwatch.GetTimestamp, checked(5L * Stopwatch.Frequency), out endpoint))
                return true;
            source.Dispose();
            return false;
        }
    }
}
#endif
