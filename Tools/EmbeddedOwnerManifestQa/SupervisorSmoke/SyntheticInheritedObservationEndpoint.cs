using System.Diagnostics;

namespace SailwindCoop.Runtime;

internal sealed partial class EmbeddedQaInheritedObservationEndpoint
{
    internal static bool TryAttachSynthetic(EmbeddedQaInheritedObservationChannel channel,
        EmbeddedQaSupervisorObservationSource source, out EmbeddedQaInheritedObservationEndpoint endpoint,
        Func<long> clock = null, long window = 0)
    {
        return TryCreate(channel, ReadHeld(channel), source, clock ?? Stopwatch.GetTimestamp,
            clock == null ? checked(5L * Stopwatch.Frequency) : window, out endpoint);
    }
}
