using System;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        internal bool HasSavedFinalDrain => !_disposed && _finalDrainPhase == FinalDrainPhase.Saved;
    }

    // A prepared candidate lends the controller only stop operations, not
    // the host or transport. The owner check is repeated for each operation.
    internal sealed class EmbeddedMenuStopTarget
    {
        private readonly WorldServerHost _host;
        private readonly Func<bool> _ownsHost;

        internal EmbeddedMenuStopTarget(WorldServerHost host, Func<bool> ownsHost)
        {
            _host = host;
            _ownsHost = ownsHost;
        }

        internal bool IsCurrent => _ownsHost();

        internal bool TryPrepare() => IsCurrent && _host.TryPrepareMenuStop();

        internal bool HasConfirmedDrain => IsCurrent && _host.PreparingStop && _host.HasSavedFinalDrain;

        // A pre-existing operator drain is not a failed menu stop.
        internal bool RequiresRecovery(bool prepared) => IsCurrent &&
            (_host.HasTerminalDrainFailure || (prepared && _host.IsDraining));

        internal void Cancel()
        {
            if (IsCurrent) _host.CancelMenuStop();
        }
    }
}
