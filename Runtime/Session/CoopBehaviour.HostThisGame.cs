#if EMBEDDED_HOST
using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BepInEx;
using SailwindCoop.Sync;
using SailwindCoop.ModApi;
using SailwindCoop.WorldServer;
using UnityEngine.SceneManagement;
using Audience = SailwindCoop.Runtime.EmbeddedHostController.StandardOwnerAudience;

namespace SailwindCoop.Runtime
{
    internal sealed class HostThisGameOptions
    {
        internal const int Maximum = 250;
        internal const string LimitRange = "2-250";

        internal Audience Audience = Audience.DirectAndSteamFriends;
        internal int Port, PlayerLimit = Maximum;
        internal bool AdvertiseLan = true;
        internal string Passcode = "";
        internal bool GuestsStartInHostCrew = true;
        private string _portText, _limitText;
        internal string PortText
        {
            get => _portText ?? Port.ToString(CultureInfo.InvariantCulture);
            set => _portText = value ?? "";
        }
        internal string LimitText
        {
            get => _limitText ?? PlayerLimit.ToString(CultureInfo.InvariantCulture);
            set => _limitText = value ?? "";
        }
        internal bool AllowsGuests => Audience != Audience.OwnerOnly;
        internal bool UsesLan => Audience == Audience.LanGuests || Audience == Audience.DirectAndSteamFriends;
        internal bool UsesSteam => Audience == Audience.SteamRelayOnly || Audience == Audience.DirectAndSteamFriends;
        internal string Access => UsesLan && UsesSteam ? "LAN + Steam friends" :
            UsesLan ? "LAN / VPN" :
            UsesSteam ? "Steam friends" :
            Audience == Audience.LocalGuests ? "This PC" : "Owner only";
        internal string GuestStartLabel => GuestsStartInHostCrew ? "Host's crew" : "Own boat & port";
        internal string GuestStartDetails => GuestsStartInHostCrew
            ? "Friends spawn on your boat in your crew."
            : "Friends choose their own port and boat.";
        internal string Details => UsesLan && UsesSteam ? "Join by IP or by Steam invitation." :
            UsesLan ? "Listens on all interfaces." :
            UsesSteam ? "Friends join by your Steam invitation. Steam must be running." :
            Audience == Audience.LocalGuests ? "Only clients on this PC can join." : "No guest connections.";
        internal string ValidationError => UsesLan && !TryLimit(out _)
            ? "Enter a player limit of " + LimitRange + ", including you."
            : "Enter a UDP port from 0 to 65535.";

        internal void ToggleGuestStartMode() => GuestsStartInHostCrew = !GuestsStartInHostCrew;

        internal void NextAccess()
        {
            Audience = Audience == Audience.OwnerOnly ? Audience.LocalGuests :
                Audience == Audience.LocalGuests ? Audience.LanGuests :
                Audience == Audience.LanGuests ? Audience.SteamRelayOnly :
                Audience == Audience.SteamRelayOnly ? Audience.DirectAndSteamFriends : Audience.OwnerOnly;
            AdvertiseLan = false;
        }

        private bool TryLimit(out int value) =>
            int.TryParse(LimitText, NumberStyles.None, CultureInfo.InvariantCulture, out value) &&
            value >= 2 && value <= Maximum;

        private bool TryPort(out int value) =>
            int.TryParse(PortText, NumberStyles.None, CultureInfo.InvariantCulture, out value) &&
            value >= 0 && value <= ushort.MaxValue;

        internal bool TryOptions(out EmbeddedHostController.EmbeddedLanBindConfig config)
        {
            config = default;
            if (!UsesLan) return true;
            if (!TryLimit(out int limit) || !TryPort(out int port)) return false;
            Port = port;
            PlayerLimit = limit;
            config = new EmbeddedHostController.EmbeddedLanBindConfig(port, AdvertiseLan, limit);
            return config.IsValid;
        }

        internal string ParchmentDetails(bool valid)
        {
            if (!valid) return ValidationError;
            string saveLine = LeavesEarlierGame
                ? "Unsaved earlier hosted game will be left out."
                : "Save & stop writes back; backup is kept.";
            if (!AllowsGuests) return saveLine + "\n" + Details;
            string netLine = UsesLan
                ? "UDP " + Port.ToString(CultureInfo.InvariantCulture) + " · Up to " +
                  PlayerLimit.ToString(CultureInfo.InvariantCulture) + " · LAN list " + (AdvertiseLan ? "on" : "off")
                : UsesSteam ? "Steam invite only. Steam must be running." : Details;
            return saveLine + "\n" + netLine + "\n" + GuestStartDetails;
        }

        internal HostThisGameSelection Selection;
        internal bool LeavesEarlierGame; // the last hosted game of this save was never written back
    }

    // The selected co-op identity is separate from the UI/dice player-identity GUID.
    // Pin only its public identity and exact regular primary, or an explicit key+backup vacancy.
    // Promotion is allowed once, from the exact profile returned by our own FirstProfile commit.
    internal sealed class HostThisGameOwnerPin
    {
        private readonly string _config, _path, _native;
        private readonly int _profile;
        private EmbeddedLocalOwnerPin _owner;
        internal HostThisGameOwnerPin(string configRoot, string nativeRoot, int profile)
        {
            if (!LocalInstanceSlot.IsValidSlot(profile)) throw new ArgumentOutOfRangeException(nameof(profile));
            _config = HostPreviewSoloImport.Source.CanonicalRoot(configRoot);
            _native = HostPreviewSoloImport.Source.CanonicalRoot(nativeRoot);
            _profile = profile;
            _path = Path.Combine(_config, "SailwindCoop", LocalInstanceSlot.FormatSlotFileName("coop_identity.key", profile));
            CheckDirectories();
            if (Exists(_path)) _owner = EmbeddedLocalOwnerPin.ReadExactPrimary(_path);
            else RequireVacantProfile();
        }

        private static bool Exists(string path) => StoppedWorldPackProof.MarkerExists(Path.GetDirectoryName(path), Path.GetFileName(path));
        private void CheckDirectories()
        {
            EmbeddedOwnedWorld.RequireUnlinkedDirectory(_config, allowMissing: false);
            EmbeddedOwnedWorld.RequireUnlinkedDirectory(Path.GetDirectoryName(_path), allowMissing: true);
        }

        private void RequireVacantProfile()
        {
            // The same read-only inventory used by the first-profile initializer. It reads no
            // actual Solo save: stale co-op character/reset evidence must not authorize departure.
            if (Exists(_path) || Exists(_path + ".bak") ||
                !SlotCharacterReset.IsEmptyForNewOwner(Path.GetDirectoryName(_path), _native, _profile))
                throw new InvalidDataException("The selected co-op identity requires recovery before hosting.");
        }
        private static InvalidDataException Changed() =>
            new InvalidDataException("The selected local co-op identity changed. Open Host this game again.");

        internal void RequireCurrent()
        {
            CheckDirectories();
            if (_owner == null)
            {
                if (Exists(_path) || Exists(_path + ".bak")) throw Changed();
                RequireVacantProfile();
                return;
            }
            if (!Exists(_path)) throw Changed();
            var actual = EmbeddedLocalOwnerPin.ReadExactPrimary(_path);
            if (!_owner.MatchesSelection(_path, actual.PlayerId, actual.PublicKey)) throw Changed();
        }

        internal void RequireObserved(EmbeddedOwnerProfile observed, bool missing)
        {
            RequireCurrent();
            if (_owner == null ? !missing || observed != null :
                missing || observed == null || !_owner.MatchesSelection(observed.KeyPath, observed.PlayerId, observed.PublicKey))
                throw Changed();
        }

        internal void AcceptCreated(string path, Guid actor, string publicKey)
        {
            if (_owner != null || !HostPreviewSoloImport.Source.SamePath(_path, path) || actor == Guid.Empty)
                throw Changed();
            CheckDirectories();
            var created = EmbeddedLocalOwnerPin.ReadExactPrimary(_path);
            if (!created.MatchesSelection(path, actor, publicKey)) throw Changed();
            _owner = created;
        }
    }

    // The title's global slot isn't the departing solo game. Keep the specific scene, native
    // slot, profile lease and number of native quest definitions to which the player consented.
    internal sealed class HostThisGameSelection
    {
        internal readonly int Slot, Scene, ProfileRevision, QuestCount;
        internal readonly string ProfileGuid, ConfigRoot, SlotPath;
        internal readonly LocalInstanceSlot.Lease Lease;
        internal readonly byte[] CatalogBytes;
        internal readonly HostThisGameOwnerPin OwnerPin;
        internal HostThisGameSelection(CoopBehaviour coop, int slot, int quests, LocalInstanceSlot.Lease lease)
        {
            if (!HostThisGameFlow.IsNativeSoloSlot(slot)) throw new ArgumentOutOfRangeException(nameof(slot));
            Lease = lease; Slot = slot; QuestCount = quests; Scene = SceneManager.GetActiveScene().handle;
            ProfileRevision = coop.ClientProfileRevision; ProfileGuid = coop.LocalProfileGuid;
            ConfigRoot = HostPreviewSoloImport.Source.CanonicalRoot(CoopPaths.ProfileRoot);
            string native = HostPreviewSoloImport.Source.CanonicalRoot(UnityEngine.Application.persistentDataPath);
            SlotPath = Path.Combine(native, "slot" + slot.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".save");
            if (!HostPreviewSoloImport.Source.SamePath(SlotPath, SaveSlots.GetSlotSavePath(slot)))
                throw new InvalidDataException("This is not the selected native solo save.");
            OwnerPin = new HostThisGameOwnerPin(ConfigRoot, native, lease.Slot);
            CatalogBytes = (byte[])ModApiRuntime.CaptureHostThisGameCatalog()?.Clone();
        }
    }

    // A single CAS-backed T09 link, retained by the T05 target for only this server session.
    // The target does not keep the scene, import, native SaveContainer or callback owner alive.
    internal sealed class HostThisGameLink
    {
        private readonly string _config, _path, _reviewedDigest;
        private readonly int _slot, _profile;
        private readonly HostedSlotLink _link;
        private bool _reopenIdentical;
        internal PlayerHomeSoloPin Home { get; set; }

        internal static HostThisGameLink ForSelection(HostThisGameSelection scope) =>
            new HostThisGameLink(scope.ConfigRoot, HostThisGameFlow.NumberedSlot(scope.Slot), scope.Lease.Slot, scope.SlotPath);

        internal HostThisGameLink(string config, int slot, int profile, string path)
            : this(config, slot, profile, path, null) { }

        internal HostThisGameLink(string config, int slot, int profile, string path, string reviewedDigest)
        {
            _config = config; _path = path; _slot = slot; _profile = profile; _reviewedDigest = reviewedDigest;
            _link = HostedSlotLink.Read(config, slot, profile) ?? new HostedSlotLink(slot, profile);
        }

        internal void CheckNoPendingLink()
        {
            // A successful replace can outlive its final marker write. Reconcile the
            // exact digest, but never block a new explicit Solo host solely because a
            // stopped world left an Open/Publishing marker. The old world stays on disk.
            if (_link.State == HostedSlotState.Publishing && _link.CompleteIfPublished(CurrentDigest()))
                _link.Write(_config);
        }

        internal bool HasUnfinishedGame => _link.CaptureUnpublished() != null;
        internal Guid WrittenBackWorld => _link.WrittenBackWorldId; // the only source of friends, see T12

        internal void CheckNewWorld(Guid world)
        {
            if (_link.CreatedWorlds.Contains(world))
                throw new InvalidOperationException("This hosted world already exists and may contain progress. It was not started.");
            CheckNoPendingLink();
        }

        internal bool Start(Guid world, string digest, Func<bool> start) => StartFresh(world, digest, start, null);

        private bool StartFresh(Guid world, string digest, Func<bool> start, Func<bool> retainsNewWorld)
        {
            // Delivery deliberately detaches from the original slot, but this operation will
            // write back to that exact slot. Verify its digest one more time and hold the regular
            // primary until the durable marker + owner gateway finish. Never re-create the
            // personal snapshot from this later read or overwrite a replacement.
            using var primary = PreparedSoloWorldImport.OpenPrimary(_path);
            if (!string.Equals(PreparedSoloWorldImport.ReadSourceDigest(primary), digest, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(EmbeddedHostController.ChangedSlotMessage);
            CheckNewWorld(world);
            var prior = _link.CaptureUnpublished();
            Home?.SaveHostedPin(_config, _slot, _profile, world, _path);
            _link.Begin(world, digest);
            _link.Write(_config); // No listener or owner connection without a durable Open.
            try
            {
                if (start()) return true;
            }
            catch
            {
                if (retainsNewWorld?.Invoke() != true) Abandon(prior);
                throw;
            }
            if (retainsNewWorld?.Invoke() != true) Abandon(prior);
            return false;
        }

        // Couple the owner's personal data and write-back target to this exact accepted start.
        // T06 binds the source before joining. T05 must not see the target unless that start succeeds.
        internal bool StartOwner(Guid world, string digest, SaveContainer source, int nativeQuestCount,
            Func<SaveContainer, int, bool> continueWorld, EmbeddedHostController host)
        {
            if (source == null || nativeQuestCount < 0 || (source.quests?.Length > 0 && nativeQuestCount == 0) ||
                continueWorld == null || host == null || host.RetainsHostedWorld || host.RecoveryRequired) return false;
            var target = Target(world, digest);
            if (!StartFresh(world, digest, () => continueWorld(source, nativeQuestCount),
                () => host.RetainsHostedWorld || host.RecoveryRequired)) return false;
            host.SlotTarget = target;
            return true;
        }

        private HostedSlotTarget Target(Guid world, string digest) => new HostedSlotTarget
        {
            Home = Home, Slot = _slot, Profile = _profile, Path = _path, ConfigRoot = _config, SourceDigest = digest, Publishing = Publishing, Published = Published,
            Personal = new OwnerPersonalRecorder(OwnerPersonalJournal.PathFor(_config, _slot, _profile, world), world),
        };

        // Continue the world which this slot was already hosted in. Unlike a fresh start the world exists and holds the newest progress.
        internal bool StartLinked(Guid world, bool replaceDiverged, SaveContainer personal, int nativeQuestCount,
            Func<SaveContainer, int, bool> continueWorld, EmbeddedHostController host)
        {
            if (personal == null || nativeQuestCount < 0 || (personal.quests?.Length > 0 && nativeQuestCount == 0) ||
                continueWorld == null || host == null || host.RetainsHostedWorld || host.RecoveryRequired) return false;
            using var primary = PreparedSoloWorldImport.OpenPrimary(_path);
            string digest = PreparedSoloWorldImport.ReadSourceDigest(primary);
            // Consent to replacing a diverged save is for the bytes shown, not every later version.
            if (!string.Equals(digest, _reviewedDigest, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("This save changed. Open Continue again.");
            var decision = _link.WorldId == world ? _link.Decide(digest) : HostedSlotDecision.None;
            if (decision == HostedSlotDecision.None)
                throw new InvalidOperationException("The last hosted game of this save changed. Open Continue again.");
            // Only the write-back to the solo slot needs this proof. The world itself is intact, so an
            // unreadable proof counts as a missing one: Continue works, and Save and stop refuses the slot.
            try { Home = PlayerHomeSoloPin.ReadHostedPin(_config, _slot, _profile, world, _path); }
            catch (Exception e)
            {
                Home = null;
                Plugin.Logger?.LogWarning("[Hosted slot] The saved house proof cannot be used: " + e.Message);
            }
            HostedSlotLink.Unpublished prior = null;
            if (decision == HostedSlotDecision.OfferRestoreDiverged)
            {
                if (!replaceDiverged) throw new InvalidDataException("This save changed. Open Continue again.");
                prior = _link.Rebase(digest);
                _link.Write(_config); // before the start, like Begin
            }
            bool Retained() => host.RetainsHostedWorld || host.RecoveryRequired;
            void Restore()
            {
                if (prior == null || Retained()) return;
                _link.Rebase(prior);
                _link.Write(_config);
            }
            bool started;
            try { started = continueWorld(personal, nativeQuestCount); }
            catch { Restore(); throw; }
            if (!started) { Restore(); return false; }
            host.SlotTarget = Target(world, digest);
            return true;
        }

        private void Abandon(HostedSlotLink.Unpublished prior)
        {
            if (prior == null) _link.Abandon();
            else _link.RestoreUnpublished(prior); // preserve the previous recovery marker and both world IDs
            _link.Write(_config);
        }

        internal void Publishing(string digest)
        {
            // T05 holds the vanilla slot's writer lease here. Do not acquire another one.
            string current = CurrentDigest();
            if (_link.CompleteIfPublished(current))
            {
                // Both fingerprints agree when the previous projection was byte-for-byte
                // identical to the predecessor. An interrupted attempt did not change this
                // running world's source, so it may still stop and publish fresh progress.
                _reopenIdentical = string.Equals(current, _link.SourceDigest, StringComparison.OrdinalIgnoreCase);
                if (!_reopenIdentical)
                {
                    _link.Write(_config);
                    throw new InvalidOperationException("The previous hosted save was already published.");
                }
            }
            if (_reopenIdentical)
            {
                if (!string.Equals(current, _link.SourceDigest, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("The native slot changed before the hosted save could be retried.");
                if (_link.State == HostedSlotState.Closed)
                {
                    _link.Write(_config); // retry a previously interrupted close, if necessary
                    _link.Begin(_link.WorldId, _link.SourceDigest);
                }
                _link.Write(_config); // same live session, never a new launch or a different world
                _reopenIdentical = false;
            }
            _link.MarkPublishing(digest); _link.Write(_config);
        }

        private string CurrentDigest()
        {
            using var file = PreparedSoloWorldImport.OpenPrimary(_path);
            using var sha = SHA256.Create();
            return BitConverter.ToString(sha.ComputeHash(file)).Replace("-", "");
        }

        internal void Published() { _link.MarkPublished(); _link.Write(_config); }
    }

    public sealed partial class CoopBehaviour
    {
        private HostThisGameFlow _hostThisGame;
        private string _hostThisGameToast;
        private bool _startingHostThisGameOwner;
        private bool _hostThisGamePrefabsRestored;
        private HostThisGameSourcePose _startingHostThisGamePose;
        private void ReportHostThisGameStatus(string text)
        {
            if (HostThisGameStage != HostThisGameStage.Starting)
                _hostThisGamePrefabsRestored = false;
            Notice(text);
            Plugin.Logger?.LogInfo("[HostThisGame] " + text);
            _notifications?.Remove(_hostThisGameToast);
            // Active progress has a dedicated native-style caption; avoid a second toast
            // over the same scene. Terminal errors still surface even if the native UI is unavailable.
            _hostThisGameToast = HostThisGameStage == HostThisGameStage.Failed ? text : null;
            if (_hostThisGameToast != null) ShowToast(_hostThisGameToast, 8f);
            if (HostThisGameStage == HostThisGameStage.Failed)
                ModApiRuntime.RebindReadyDirectoryIfIdle();
        }
        private void CancelHostThisGameOnShutdown()
        {
            _hostThisGamePrefabsRestored = false;
            _hostThisGame?.Shutdown();
            ModApiRuntime.RebindReadyDirectoryIfIdle();
        }

        // A transport that is still starting or a retained guest copy is not a solo world.
        private bool InHostThisGameMultiplayer => CurrentMainMenuExitMode != MainMenuExitMode.Solo ||
            HasModMultiplayerWorldContext || _ownerJoin != null || _activeJoinTarget != null ||
            _sessionJoinTarget != null || _retryJoinTarget != null || BorrowedTitleHoldsSaves ||
            Dedicated?.State != DedicatedClientState.Idle || EmbeddedHost?.RetainsHostedWorld != false;

        internal bool IsHostThisGameVisible => HostThisGameFlow.Offered && GameState.playing &&
            new HostThisGameFlow.Conditions { Playing = true, Slot = SaveSlots.currentSlot, Coop = InHostThisGameMultiplayer }.Visible;

        private HostThisGameFlow.Conditions ObserveSoloHost()
        {
            bool playing = GameState.playing;
            return new HostThisGameFlow.Conditions {
                Playing = playing, Coop = InHostThisGameMultiplayer, Slot = playing ? SaveSlots.currentSlot : -1,
                Bed = GameState.inBed != null || GameState.sleeping, Shipyard = GameState.currentShipyard != null,
                Recovering = GameState.recovering || LocalInstanceSlot.ActiveResetRequiresRecovery || EmbeddedHost?.RecoveryRequired == true,
                Loading = GameState.currentlyLoading || GameState.changingStartRegion || _leavingWorld || _returningToMainMenu,
                SaveBusy = _waitingForOwnSave || LocalSaveState.HostSaveBusy() || SavePatches.WorldSaveBusy,
                ImportBusy = HostPreviewSoloImport.OperationInFlight,
                CanSave = SaveLoadManager.instance != null && SaveLoadManager.readyToSave,
                Profile = LocalInstanceSlot.ReadActiveOwnerLease() != null,
                QuestCount = playing && Quests.instance != null && Quests.instance.currentQuests != null
                    ? Quests.instance.currentQuests.Length : -1
            };
        }

        internal bool CanHostThisGame(out string reason)
        {
#if !THUNDERSTORE
            if (ModSessionFilter.IsActive)
            {
                reason = "Restore all mods and restart before hosting.";
                return false;
            }
#endif
            try { reason = _hostThisGame?.Running == true ? "Hosting this game is already in progress." : ObserveSoloHost().Refusal; }
            catch (Exception ex) { reason = "This solo game is not ready to host: " + ex.Message; }
            return string.IsNullOrEmpty(reason);
        }

        internal HostThisGameOptions CaptureHostThisGameOptions(out string error)
        {
            if (!CanHostThisGame(out error)) return null;
            try
            {
                var state = ObserveSoloHost();
                var lease = LocalInstanceSlot.ReadActiveOwnerLease();
                if (lease == null || state.Refusal != null) throw new InvalidOperationException(state.Refusal ?? "The local profile changed.");
                if (SlotCharacterReset.HasPendingMarker(lease.LockPath)) throw new InvalidOperationException("Finish local profile recovery first.");
                var selected = new HostThisGameSelection(this, state.Slot, state.QuestCount, lease);
                HostPreviewSoloImport.RequireNoPending(selected);
                var link = HostThisGameLink.ForSelection(selected);
                link.CheckNoPendingLink();
                return new HostThisGameOptions { Port = Plugin.Cfg.Port.Value, Selection = selected, LeavesEarlierGame = link.HasUnfinishedGame };
            }
            catch (Exception ex) { error = ex.Message; return null; }
        }

        internal bool TryHostThisGame(HostThisGameOptions options, out string error)
        {
            if (!CanHostThisGame(out error)) return false;
            if (options == null) { error = "Confirm which solo game to host."; return false; }
            try
            {
                // DevConsole callers may supply connection options directly. The menu always
                // supplies its original captured selection; never replace a stale confirmation.
                var scope = options.Selection ?? CaptureHostThisGameOptions(out error)?.Selection;
                if (scope == null) return false;
                var run = new SoloHostRun(this, scope, options);
                if (!run.CanStart(out error)) return false;
                _hostThisGamePrefabsRestored = false;
                return (_hostThisGame ??= new HostThisGameFlow(ReportHostThisGameStatus)).Begin(run, out error);
            }
            catch (Exception ex) { error = ex.Message; return false; }
        }

        internal HostThisGameStage HostThisGameStage => _hostThisGame?.Stage ?? HostThisGameStage.Idle;
        // The flow owns this interval. Cancellation, failure, shutdown and post-verification start all leave it.
        internal bool RestoringHostThisGamePrefabs => HostThisGameStage == HostThisGameStage.ReturningToTitle ||
            HostThisGameStage == HostThisGameStage.Importing || HostThisGameStage == HostThisGameStage.AskingCarryover ||
            (HostThisGameStage == HostThisGameStage.Starting && !_hostThisGamePrefabsRestored);
        internal string HostThisGameStatus => _hostThisGame?.Status ?? "";
        private void TickHostThisGame() => _hostThisGame?.Tick();
        internal void AnswerHostThisGameCarryover(bool hostWithout) => _hostThisGame?.AnswerCarryover(hostWithout);
        internal bool TryCancelHostThisGamePresentation()
        {
            // Before the listener starts we can cancel the import; after accepting the
            // owner route, its normal terminal join/teardown owns scene and server cleanup.
            if (_hostThisGame?.Stage != HostThisGameStage.Importing &&
                _hostThisGame?.Stage != HostThisGameStage.Starting) return false;
            _hostThisGame.Cancel("Hosting was cancelled. Your solo save was not replaced.");
            return true;
        }
        internal void CancelHostThisGameForTitleAction()
        {
            if (!GameState.playing) HandleOtherTitleAction();
        }

        private void HandleOtherTitleAction()
        {
            if (_hostThisGame == null || _hostThisGame.Stage == HostThisGameStage.JoiningOwner) return;
            if (_hostThisGame.Stage == HostThisGameStage.Failed)
            {
                if (LastNotice == _hostThisGame.Status) ClearNotice();
                _notifications?.Remove(_hostThisGameToast);
                _hostThisGamePrefabsRestored = false;
                _hostThisGame.Shutdown(); // an explicit new action owns the next status
                ModApiRuntime.RebindReadyDirectoryIfIdle();
            }
            else _hostThisGame.Cancel("Another title action was selected. Hosting was cancelled.");
        }

        internal bool AllowHostThisGameNativeLoad(bool isContinue, int backupIndex)
        {
            var stage = HostThisGameStage;
            var client = Dedicated;
            var link = _ownerJoin;
            // LoadDedicatedBootstrapWorld records the reserved slot before calling
            // ButtonClick(slot, 0), including the older direct-disk fallback.
            // A foreign load must not be mistaken for this owner's scene by the
            // observing coroutine, even if it is invoked by another mod.
            bool ownsLoad = stage == HostThisGameStage.JoiningOwner && isContinue && backupIndex == 0 &&
                client != null && link?.Target != null && ReferenceEquals(link.Owner.Client, client) &&
                OwnsDedicatedAttempt(client, link.Target, link.Ticket) && client.IsCurrentJoin(link.Ticket) &&
                client.PendingSpawnGrant != null && _dedicatedSlotSaved &&
                _dedicatedSavedTargetSlot == CoopSettingsLogic.DedicatedCoopSaveSlot &&
                SaveSlots.currentSlot == CoopSettingsLogic.DedicatedCoopSaveSlot;
            return HostThisGameFlow.AllowsNativeLoad(stage, isContinue, backupIndex, ownsLoad);
        }

        // Native New starts a camera animation before setting GameState.playing. Cancel on
        // the accepted load itself, not just an eventually visible frame flag. Never
        // intercept the native load started by our own canonical owner connection.
        internal void CancelHostThisGameForNativeLoad()
        {
            // The actual StartMenu.LoadGame is later than TryStartContinue. Do not
            // mistake our own staged native reload for a competing Solo selection.
            if (!_startingHostThisGameOwner &&
                !(_hostThisGame?.Stage == HostThisGameStage.JoiningOwner && _loadingDedicatedStagedWorld))
                HandleOtherTitleAction();
        }

        private sealed class SoloHostRun : HostThisGameFlow.IRun
        {
            private readonly CoopBehaviour _coop;
            private readonly HostThisGameSelection _scope;
            private readonly Audience _audience;
            private readonly EmbeddedHostController.EmbeddedLanBindConfig _lan;
            private readonly string _passcode;
            private readonly bool _guestsStartInHostCrew;
            private readonly bool _optionsValid;
            private readonly HostThisGameLink _link;
            private readonly Guid _hostAttempt = Guid.NewGuid();
            private EmbeddedHostController.OwnerLink _acceptedOwner;
            private SaveContainer _personal;
            private HostThisGameSourcePose _sourcePose;
            private HostThisGameSourcePose.NativeFrame _beforeSaveFrame;
            private string _sourceDigest;
            private SharedPrefabRegistry.HostThisGamePrefabApproval _prefabApproval;
            private Task<HostedCarryoverSource> _carryover;

            internal SoloHostRun(CoopBehaviour coop, HostThisGameSelection scope, HostThisGameOptions options)
            {
                _coop = coop; _scope = scope; _audience = options.Audience; _passcode = options.Passcode ?? "";
                _guestsStartInHostCrew = options.GuestsStartInHostCrew;
                _optionsValid = options.TryOptions(out _lan);
                _link = HostThisGameLink.ForSelection(scope);
            }

            internal bool CanStart(out string error)
            {
                error = null;
                if (!Current(true) || Quests.instance?.currentQuests?.Length != _scope.QuestCount)
                    error = "The loaded slot, quest list or local profile changed. Open Host this game again.";
                else if (!_optionsValid || !EmbeddedHostController.IsValidStandardOwnerStartOptions(_audience, _lan))
                    error = "The host access, port or player limit is invalid.";
                else if (SlotCharacterReset.HasPendingMarker(_scope.Lease.LockPath))
                    error = "Finish local profile recovery first.";
                else
                {
                    HostPreviewSoloImport.RequireNoPending(_scope);
                    _link.CheckNoPendingLink();
                }
                return error == null;
            }

            private bool SameProfile() => LocalInstanceSlot.IsActiveOwnerLease(_scope.Lease) &&
                string.Equals(_coop.LocalProfileGuid, _scope.ProfileGuid, StringComparison.Ordinal);

            // TeardownSession("leave-world") bumps the UI revision exactly once. Switching
            // away and back still cannot reuse the original owner lease. The worker must
            // never read Unity objects, the current scene or the game's current slot.
            private bool TitleProfileCurrent() => SameProfile() &&
                Volatile.Read(ref _coop._clientProfileRevision) == unchecked(_scope.ProfileRevision + 1);

            public bool Current(bool inSolo)
            {
                if (!inSolo) return TitleProfileCurrent();
                return GameState.playing && SameProfile() && _coop.ClientProfileRevision == _scope.ProfileRevision &&
                    SaveSlots.currentSlot == _scope.Slot && SceneManager.GetActiveScene().handle == _scope.Scene &&
                    !_coop.InHostThisGameMultiplayer && RequireOwnerMatches() && RequireCatalogMatches();
            }

            private bool RequireOwnerMatches()
            {
                _scope.OwnerPin.RequireCurrent();
                return true;
            }

            private bool RequireCatalogMatches()
            {
                // Capture again only on the confirmed save/departure path, while the actual Solo
                // templates are available. No authoring or Unity inspection happens on the worker.
                byte[] current = ModApiRuntime.CaptureHostThisGameCatalog();
                byte[] approved = _scope.CatalogBytes;
                if ((current == null && approved == null) ||
                    (current != null && approved != null && current.SequenceEqual(approved))) return true;
                throw new InvalidDataException("Local World Content changed. Reopen Host this game.");
            }

            public bool TitleIdle => _coop.IsOwnerAtIdleTitle() &&
                !_coop.EmbeddedHost.RetainsHostedWorld && !_coop.EmbeddedHost.RecoveryRequired;

            public void Save(Func<bool> saved, Action title, Action<string> failed)
            {
                _beforeSaveFrame = HostThisGameSourcePose.CaptureNativeFrame();
                LiveFleetSlots.Capture();
                _coop.SaveOwnWorldForHosting(saved, BeforeUnload, title, failed);
            }

            private bool BeforeUnload()
            {
                if (!Current(true)) return false;
                // The exact post-save source is already captured. Check the installed native
                // templates while the Solo scene still owns its prefab directory, not on the worker.
                if (_personal != null)
                {
                    OwnerPersonalOverlay.RequireColdHostChartConservation(_personal);
                    var frame = HostThisGameSourcePose.CaptureNativeFrame();
                    if (!_beforeSaveFrame.Matches(frame))
                        throw new InvalidDataException("Your support vessel changed while saving. Hosting stopped without leaving the world.");
                    _sourcePose = HostThisGameSourcePose.FromSavedPose(_personal, _sourceDigest, frame.Scene, frame.Offset, frame.Rotation);
                    _sourcePose.Home = PlayerHomeCompat.CaptureSolo(_scope.SlotPath, _scope.Slot, _personal);
                    _sourcePose.StockFishingHooks = BetterFishingSwapLureClient.CaptureNativeStockHooks(_personal);
                    ModApiRuntime.RequireHostThisGameNativePrefabs(_personal, requireDirectory: true);
                    _prefabApproval = ModApiRuntime.CaptureHostThisGamePrefabApproval(_personal);
                    _sourcePose.Prefabs = HostThisGamePrefabSnapshot.CaptureLive(_personal, _sourceDigest, _hostAttempt);
                    var previewCatalog = _scope.CatalogBytes == null ? null : WorldContentCatalog.Parse(_scope.CatalogBytes, ItemCatalogService.Default);
                    HostedPrefabRequirementPlan.Plan(
                        _personal.savedPrefabs?.Where(row => row != null).Select(row => row.prefabIndex),
                        _sourcePose.Prefabs.CopyGroups(), _sourcePose.Prefabs.CopyCapabilities(),
                        _sourcePose.Prefabs.CopyLegacyRequirements(), previewCatalog, allowAnonymousLocal: true);
                }
                return true;
            }

            public byte[] ReadSlot()
            {
                using var file = PreparedSoloWorldImport.OpenPrimary(_scope.SlotPath);
                if (file.Length <= 0 || file.Length > 128L * 1024 * 1024)
                    throw new InvalidDataException("The selected native save is empty or outside Solo import limits.");
                using var input = new BinaryReader(file, Encoding.UTF8, leaveOpen: true);
                int length = checked((int)file.Length);
                var bytes = input.ReadBytes(length);
                if (bytes.Length != length || file.ReadByte() != -1) throw new IOException("The native save changed while being read.");
                return bytes;
            }

            public void SetSource(byte[] bytes)
            {
                _personal = WorldPackExporter.ReadTrustedLocalSave(bytes);
                _sourceDigest = HostThisGameFlow.Digest(bytes);
            }
            public HostThisGameFlow.IImport OpenImport() =>
                new HostingImport(new HostPreviewSoloImport(_scope.Lease, TitleProfileCurrent, _scope.Slot, _scope.OwnerPin, _scope.CatalogBytes, _sourcePose));

            public void CheckNewWorld(Guid world) => _link.CheckNewWorld(world);

            public bool? PrepareCarryover(Guid world, out string reason)
            {
                reason = null;
                Guid previous = _link.WrittenBackWorld;
                if (previous == Guid.Empty) return true;
                if (_carryover == null)
                {
                    string root = EmbeddedLocalProfilePaths.WorldsUnder(_scope.ConfigRoot);
                    string key = Path.Combine(_scope.ConfigRoot, "SailwindCoop",
                        EmbeddedLocalProfilePaths.FormatSlotFileName("coop_identity.key", _scope.Lease.Slot));
                    _carryover = Task.Run(() => ReadCarryover(root, previous, world, key));
                }
                if (!_carryover.IsCompleted) return null;
                if (_carryover.Status == TaskStatus.RanToCompletion) return true;
                var error = _carryover.Exception?.GetBaseException();
                Plugin.Logger?.LogWarning("[HostThisGame] Could not take the friends of the last hosted game: " + error);
                reason = error?.Message;
                return false;
            }

            private static HostedCarryoverSource ReadCarryover(string root, Guid previous, Guid world, string key)
            {
                var source = HostedCarryoverSource.Read(root, previous, key);
                // The real run repeats this on the same two worlds, so an error shows up here, before anything is written.
                if (source.Try(Path.Combine(root, world.ToString("N"))) == null)
                    throw new InvalidDataException("The new hosted world does not accept them");
                return source;
            }

            public void SkipCarryover() => _carryover = null;

            public bool Start(Guid world, string digest)
            {
                if (!TitleIdle || !Current(false)) return false;
                _scope.OwnerPin.RequireCurrent();
                ModApiRuntime.RequireHostThisGameCatalogCurrent(_scope.CatalogBytes);
                ModApiRuntime.ReapplyHostThisGamePrefabApproval(_prefabApproval);
                ModApiRuntime.RequireHostThisGameNativePrefabs(_personal, requireDirectory: false);
                _coop._hostThisGamePrefabsRestored = true;
                ModApiRuntime.RebindReadyDirectoryIfIdle();
                if (!_coop.HostActions.TryListOwnedWorlds(out var worlds, out string error))
                    throw new InvalidOperationException(error);
                var selected = worlds.SingleOrDefault(w => w.WorldGuid == world && w.CanContinue);
                if (selected == null) throw new InvalidOperationException("The imported world is not available for Continue.");
                bool Continue(SaveContainer source, int count)
                {
                    _scope.OwnerPin.RequireCurrent();
                    _coop._startingHostThisGameOwner = true;
                    _coop._startingHostThisGamePose = _sourcePose;
                    try
                    {
                        return _coop.HostActions.TryStartContinue(selected, _audience, _lan, _passcode, source, count,
                            _carryover?.Status == TaskStatus.RanToCompletion ? _carryover.Result : null,
                            _guestsStartInHostCrew);
                    }
                    finally { _coop._startingHostThisGamePose = null; _coop._startingHostThisGameOwner = false; }
                }
                using var homeFile = _sourcePose?.Home?.OpenWitness(_scope.SlotPath);
                if (homeFile == null && PlayerHomeSoloPin.Exists(_scope.SlotPath, _scope.Slot))
                    throw new InvalidDataException("The selected Player Home file changed. Open Host this game again.");
                _link.Home = _sourcePose?.Home;
                if (!_link.StartOwner(world, digest, _personal, _scope.QuestCount, Continue, _coop.EmbeddedHost))
                    return false;
                // The gateway accepts exactly one canonical loopback connection,
                // not an already Playing owner or a future reconnect.
                _acceptedOwner = _coop._ownerJoin;
                return true;
            }

            public bool? PollOwner(out string failure)
            {
                var client = _acceptedOwner?.Owner.Client;
                if (_acceptedOwner != null && ReferenceEquals(_coop._ownerJoin, _acceptedOwner) &&
                    ReferenceEquals(_coop.Dedicated, client) && client.JoinTicket == _acceptedOwner.Ticket)
                {
                    if (_coop.EmbeddedOwnerPlaying)
                    {
                        failure = null;
                        return true;
                    }
                    // T08 must not show or conceal an interactive newcomer picker:
                    // a verified owner resume must already have an authoritative pose.
                    // Ordinary guests keep their normal spawn-choice workflow.
                    if (client.State == DedicatedClientState.WaitingSpawnSelection)
                    {
                        failure = "The imported owner could not resume at the saved position. Your solo save was not replaced.";
                        _coop.HandleDedicatedDisconnected(failure);
                        return false;
                    }
                    if (client.IsCurrentJoin(_acceptedOwner.Ticket))
                    {
                        failure = null;
                        return null;
                    }
                }
                // A failed connection may already have durably claimed the imported owner.
                // Keep the link Open for explicit recovery, not an unsafe silent reimport.
                failure = string.IsNullOrEmpty(_coop.JoinFailure)
                    ? "Could not join your hosted world. Your solo save was not replaced."
                    : _coop.JoinFailure;
                return false;
            }
        }

        private sealed class HostingImport : HostThisGameFlow.IImport
        {
            private readonly HostPreviewSoloImport _native;
            internal HostingImport(HostPreviewSoloImport native) { _native = native; }
            public HostThisGameFlow.ImportPage Poll()
            {
                _native.Poll();
                if (_native.Busy) return null;
                var p = _native.Current;
                var next = p.Next switch {
                    HostPreviewSoloImport.Step.Inspect => HostThisGameFlow.ImportStep.Inspect,
                    HostPreviewSoloImport.Step.SetUpProfile => HostThisGameFlow.ImportStep.SetUpProfile,
                    HostPreviewSoloImport.Step.Stage => HostThisGameFlow.ImportStep.Stage,
                    HostPreviewSoloImport.Step.Deliver => HostThisGameFlow.ImportStep.Deliver,
                    HostPreviewSoloImport.Step.Activate => HostThisGameFlow.ImportStep.Activate,
                    HostPreviewSoloImport.Step.Done => HostThisGameFlow.ImportStep.Done,
                    _ => throw new InvalidDataException("Unknown Solo import step.") };
                return new HostThisGameFlow.ImportPage(next, p.Import?.WorldId ?? Guid.Empty, p.Import?.Digest, p.Error);
            }
            public void Confirm()
            {
                Plugin.Logger?.LogInfo("[HostThisGame] Import step: " + _native.Current.Next);
                _native.Confirm(_native.Current);
                if (!_native.Busy) throw new InvalidOperationException(_native.Current.Error ?? "The Solo import was not accepted.");
            }
            public void Close() => _native.Close();
        }
    }
}
#endif
