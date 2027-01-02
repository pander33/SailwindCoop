using System;
using System.IO;
using BepInEx;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Runtime
{
    /// <summary>
    /// Single M4 Host action gateway shared by the F8 (<see cref="CoopMenuUI"/>)
    /// and 3D title/pause menu (<see cref="GameMenuUI"/>) surfaces.
    /// Never mints keys during listing/Continue, and routes
    /// every start, lock, pause, checkpoint, and stop command through the single canonical
    /// <see cref="EmbeddedHostController"/>.
    /// </summary>
    internal sealed partial class EmbeddedHostActionGateway
    {
        private readonly CoopBehaviour _coop;

        internal EmbeddedHostActionGateway(CoopBehaviour coop)
        {
            _coop = coop ?? throw new ArgumentNullException(nameof(coop));
        }

        internal EmbeddedHostStatus ReadStatus() => _coop.ReadEmbeddedHostStatus();

        internal bool TryListOwnedWorlds(out EmbeddedOwnedWorldSummary[] worlds, out string error)
        {
            worlds = Array.Empty<EmbeddedOwnedWorldSummary>();
            error = "";
            if (IsolatedUnityQa.FixtureBuild)
            {
                error = "Standard owned world listing is unavailable in isolated QA fixture builds.";
                return false;
            }
            try
            {
                if (!EmbeddedOwnerProfile.TryReadForListing(CoopPaths.ProfileRoot, out var profile,
                    out bool missingKey, out error))
                    return false;
                if (missingKey || profile == null)
                    return true;
                worlds = EmbeddedOwnedWorld.ListSummaries(profile.WorldRoot, profile.KeyPath);
                return true;
            }
            catch (Exception e) when (EmbeddedOwnerProfile.IsReadFailure(e) ||
                e is IOException || e is InvalidDataException || e is UnauthorizedAccessException)
            {
                error = e.Message;
                return false;
            }
        }

        internal bool TryStartNew(EmbeddedHostController.StandardOwnerAudience audience,
            EmbeddedHostController.EmbeddedLanBindConfig lanConfig = default, string passcode = "")
        {
            _coop.EmbeddedHost?.ClearSlotTargetBeforeOrdinaryStart();
            return _coop.TryStartNewStandardEmbeddedOwnerWithAudience(audience, lanConfig, passcode);
        }

        internal bool TryStartContinue(EmbeddedOwnedWorldSummary displayed, EmbeddedHostController.StandardOwnerAudience audience,
            EmbeddedHostController.EmbeddedLanBindConfig lanConfig = default, string passcode = "",
            SaveContainer ownerPersonalSource = null, int nativeQuestCount = 0, HostedCarryoverSource carryover = null,
            bool guestsStartInHostCrew = true)
        {
            _coop.EmbeddedHost?.ClearSlotTargetBeforeOrdinaryStart();
            if (displayed?.CanContinue != true) return false;
            return _coop.TryStartContinueStandardEmbeddedOwnerWithAudience(displayed, audience, lanConfig, passcode, ownerPersonalSource, nativeQuestCount, carryover, guestsStartInHostCrew);
        }

        internal bool TrySetSessionLocked(bool locked, out bool effectiveLocked)
        {
            effectiveLocked = false;
            var host = _coop.EmbeddedHost;
            var client = _coop.Dedicated;
            return host != null && client != null &&
                host.TrySetCanonicalSessionLocked(client, locked, out effectiveLocked);
        }

        internal bool TrySetWorldPaused(bool? paused, out bool effectivePaused)
        {
            effectivePaused = false;
            var host = _coop.EmbeddedHost;
            var client = _coop.Dedicated;
            return host != null && client != null &&
                host.TrySetCanonicalWorldPaused(client, paused, out effectivePaused);
        }

        internal bool TrySetPassOutRecoverToPort(bool? recoverToPort, out bool effective)
        {
            effective = false;
            var host = _coop.EmbeddedHost;
            var client = _coop.Dedicated;
            return host != null && client != null &&
                host.TrySetCanonicalPassOutRecoverToPort(client, recoverToPort, out effective);
        }

        internal bool TrySetShopsOpenAtNight(bool? open, out bool effective)
        {
            effective = false;
            var host = _coop.EmbeddedHost;
            var client = _coop.Dedicated;
            return host != null && client != null &&
                host.TrySetCanonicalShopsOpenAtNight(client, open, out effective);
        }

        internal bool TryWriteCheckpoint(out long generation, out string error)
        {
            generation = 0L;
            error = "The Embedded host is unavailable.";
            var host = _coop.EmbeddedHost;
            var client = _coop.Dedicated;
            if (host == null || client == null) return false;
            return host.TryWriteCanonicalCheckpoint(client, out generation, out error);
        }

        internal bool TryCancelOwnerReconnectForStop()
        {
            var host = _coop.EmbeddedHost;
            return host != null && !host.RecoveryRequired && host.OwnerReconnect.CancelForStop();
        }

        internal bool TryRequestSaveAndEndSession(out string error)
        {
            error = "";
            var host = _coop.EmbeddedHost;
            if (host != null && !host.RecoveryRequired &&
                host.OwnerReconnect.Phase == EmbeddedOwnerReconnectPhase.StopRequested)
                return _coop.TryEndStoppedOwnerReconnect(out error);
            if (host == null || !_coop.HasCanonicalOwnerSession)
            {
                error = "No active canonical Embedded host session to save and end.";
                return false;
            }
            if (host.RecoveryRequired)
            {
                error = string.IsNullOrWhiteSpace(host.RecoveryMessage)
                    ? "World storage recovery is required before saving."
                    : host.RecoveryMessage;
                return false;
            }
            if (host.OwnerReconnect.Phase != EmbeddedOwnerReconnectPhase.Idle ||
                ReadStatus().Stage == EmbeddedHostStage.RecoveringOwner)
            {
                error = "The owner connection is currently recovering. Wait for reconnect or cancel recovery to stop.";
                return false;
            }
            var approval = _coop.CaptureMainMenuExitApproval();
            return _coop.TryReturnToMainMenu(approval, out error);
        }
    }

    public sealed partial class CoopBehaviour
    {
        private EmbeddedHostActionGateway _hostActions;
        internal EmbeddedHostActionGateway HostActions => _hostActions ?? (_hostActions = new EmbeddedHostActionGateway(this));
        internal bool HasCanonicalOwnerSession => _ownerJoin != null && CurrentMainMenuExitMode == MainMenuExitMode.EmbeddedHost;

        internal bool TryStartNewStandardEmbeddedOwnerWithAudience(
            EmbeddedHostController.StandardOwnerAudience audience,
            EmbeddedHostController.EmbeddedLanBindConfig lanConfig = default, string passcode = "")
        {
            if (!EmbeddedHostController.IsValidStandardOwnerStartOptions(audience, lanConfig))
                return false;
            var client = Dedicated;
            var host = EmbeddedHost;
            return !IsolatedUnityQa.FixtureBuild && CanStartOwner() &&
                !host.RetainsHostedWorld && !host.RecoveryRequired &&
                client.TryPrepareExplicitNewOwnerProfile(out var profile) &&
                ReferenceEquals(client, Dedicated) && ReferenceEquals(host, EmbeddedHost) &&
                TrySelectStandardOwnedWorldForProfile(profile, null, out var selection) &&
                host.TryPrepareStandardEmbeddedOwner(client, selection, out var preparation, audience, lanConfig, passcode) &&
                TryStartPreparedOwner(host, preparation, passcode);
        }

        internal bool TryStartContinueStandardEmbeddedOwnerWithAudience(EmbeddedOwnedWorldSummary displayed,
            EmbeddedHostController.StandardOwnerAudience audience,
            EmbeddedHostController.EmbeddedLanBindConfig lanConfig = default, string passcode = "",
            SaveContainer ownerPersonalSource = null, int nativeQuestCount = 0, HostedCarryoverSource carryover = null,
            bool guestsStartInHostCrew = true)
        {
            if (ownerPersonalSource?.quests?.Length > 0 && nativeQuestCount <= 0) return false;
            if (displayed?.CanContinue != true || displayed.WorldGuid == Guid.Empty ||
                !EmbeddedHostController.IsValidStandardOwnerStartOptions(audience, lanConfig))
                return false;
            var client = Dedicated;
            var host = EmbeddedHost;
            if (IsolatedUnityQa.FixtureBuild || !CanStartOwner() ||
                host.RetainsHostedWorld || host.RecoveryRequired ||
                !TrySelectStandardEmbeddedOwnedWorld(displayed.WorldGuid, out var selection) ||
                !selection.OwnedWorld.MatchesListing(displayed)) return false;
            selection.Carryover = carryover;
            return ReferenceEquals(client, Dedicated) && ReferenceEquals(host, EmbeddedHost) &&
                host.TryPrepareStandardEmbeddedOwner(client, selection, out var preparation, audience, lanConfig, passcode, guestsStartInHostCrew) &&
                TryStartPreparedOwner(host, preparation, passcode, ownerPersonalSource, nativeQuestCount);
        }
    }
}
