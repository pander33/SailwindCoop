using System;
using System.IO;

namespace SailwindCoop.WorldServer
{
    internal sealed partial class EmbeddedStartCandidates
    {
        private bool CanRunBoundOwnerControl(Ticket ticket, out WorldServerHost host, out LiteNetLibWorldTransport transport)
        {
            host = _host;
            transport = _transport;
            return !_disposed && !_pollingOwner && OwnsCandidate(ticket) &&
                host != null && transport != null &&
                host.CanPumpEmbeddedWorld && !host.PreparingStop && !host.RequiresStorageRecovery &&
                transport.IsBoundEmbeddedOwnerLoopback;
        }

        internal bool TryReadOwnerWorldIdentity(Ticket ticket, out string worldId, out ulong worldEpoch)
        {
            worldId = "";
            worldEpoch = 0UL;
            var host = _host;
            if (_disposed || !OwnsCandidate(ticket) || host?.CanPumpEmbeddedWorld != true ||
                _transport?.IsBoundEmbeddedOwnerLoopback != true)
                return false;
            worldId = host.Database?.WorldId ?? "";
            worldEpoch = host.Database?.WorldEpoch ?? 0UL;
            return !string.IsNullOrWhiteSpace(worldId) && worldEpoch != 0UL;
        }

        internal bool TrySetSessionLocked(Ticket ticket, bool locked, out bool effectiveLocked)
        {
            effectiveLocked = false;
            if (!CanRunBoundOwnerControl(ticket, out var host, out var transport))
                return false;
            host.SetSessionLocked(locked);
            if (_disposed || !OwnsCandidate(ticket) || !ReferenceEquals(_host, host) ||
                !ReferenceEquals(_transport, transport) || !host.CanPumpEmbeddedWorld ||
                host.PreparingStop || host.RequiresStorageRecovery)
                return false;
            effectiveLocked = host.IsSessionLocked;
            return effectiveLocked == locked;
        }

        internal bool TrySetWorldPaused(Ticket ticket, bool? paused, out bool effectivePaused)
        {
            effectivePaused = false;
            if (!CanRunBoundOwnerControl(ticket, out var host, out var transport))
                return false;
            if (!host.TrySetEmbeddedWorldPaused(paused, out effectivePaused))
                return false;
            if (_disposed || !OwnsCandidate(ticket) || !ReferenceEquals(_host, host) ||
                !ReferenceEquals(_transport, transport) || !host.CanPumpEmbeddedWorld ||
                host.PreparingStop || host.RequiresStorageRecovery)
                return false;
            return host.IsPaused == effectivePaused;
        }

        internal bool TrySetPassOutRecoverToPort(Ticket ticket, bool? recoverToPort, out bool effective)
        {
            effective = false;
            if (!CanRunBoundOwnerControl(ticket, out var host, out var transport))
                return false;
            if (!host.TrySetEmbeddedPassOutRecoverToPort(recoverToPort, out effective))
                return false;
            if (_disposed || !OwnsCandidate(ticket) || !ReferenceEquals(_host, host) ||
                !ReferenceEquals(_transport, transport) || !host.CanPumpEmbeddedWorld ||
                host.PreparingStop || host.RequiresStorageRecovery)
                return false;
            return host.PassOutRecoverToPort == effective;
        }

        internal bool TrySetShopsOpenAtNight(Ticket ticket, bool? open, out bool effective)
        {
            effective = false;
            if (!CanRunBoundOwnerControl(ticket, out var host, out var transport))
                return false;
            if (!host.TrySetEmbeddedShopsOpenAtNight(open, out effective))
                return false;
            if (_disposed || !OwnsCandidate(ticket) || !ReferenceEquals(_host, host) ||
                !ReferenceEquals(_transport, transport) || !host.CanPumpEmbeddedWorld ||
                host.PreparingStop || host.RequiresStorageRecovery)
                return false;
            return host.ShopsOpenAtNight == effective;
        }

        internal bool TryWriteCheckpoint(Ticket ticket, out long generation, out bool recoveryRequired, out string error)
        {
            generation = 0L;
            recoveryRequired = false;
            error = "The Embedded server is not ready to write a checkpoint.";
            var host = _host;
            if (!_disposed && OwnsCandidate(ticket) && host?.RequiresStorageRecovery == true)
            {
                recoveryRequired = true;
                error = "World storage recovery required: " + (host.Wal?.RecoveryFailure.ToString() ?? "storage fault");
                return false;
            }
            if (!CanRunBoundOwnerControl(ticket, out host, out var transport))
                return false;
            try
            {
                var manifest = host.WriteEmbeddedCheckpoint();
                if (manifest == null)
                {
                    recoveryRequired = host.RequiresStorageRecovery;
                    error = "Checkpoint did not produce a generation manifest.";
                    return false;
                }
                if (_disposed || !OwnsCandidate(ticket) || !ReferenceEquals(_host, host) ||
                    !ReferenceEquals(_transport, transport))
                {
                    recoveryRequired = host.RequiresStorageRecovery;
                    error = "The Embedded candidate changed while writing the checkpoint.";
                    return false;
                }
                generation = manifest.Generation;
                error = "";
                return true;
            }
            catch (WalRecoveryRequiredException ex)
            {
                recoveryRequired = true;
                error = ex.Message;
                return false;
            }
            catch (IOException ex)
            {
                recoveryRequired = host.RequiresStorageRecovery;
                error = ex.Message;
                return false;
            }
            catch (Exception ex)
            {
                recoveryRequired = host.RequiresStorageRecovery;
                error = ex.Message;
                return false;
            }
        }
    }
}
