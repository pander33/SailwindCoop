namespace SailwindCoop.Runtime;

// This constructor never compiles into the plugin. The smoke executable links
// only the shared public shape/reader, not the Unity-backed producers.
internal sealed partial class EmbeddedQaSupervisorObservationSource
{
    internal static EmbeddedQaSupervisorObservationSource CreateSynthetic(EmbeddedQaPublicObservation snapshot,
        Func<bool> current) => new EmbeddedQaSupervisorObservationSource(snapshot, current);
}
