#if EMBEDDED_HOST
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using BepInEx;
using SailwindCoop.Sync;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Runtime
{
    // One instance per open setup. The only live caller supplies a numbered
    // vanilla slot, never a path. Unity and the profile UI are sampled on the
    // main thread. The worker uses files, DTOs and the same exact lease only.
    internal sealed partial class HostPreviewSoloImport
    {
        internal enum Step { Inspect, SetUpProfile, Stage, Deliver, Activate, Done }

        internal sealed class Page
        {
            internal readonly Step Next;
            internal readonly string Text;
            internal readonly string Error;
            internal readonly Approval Import;
            internal readonly FirstProfile NewProfile;
            internal readonly FirstProfile.HeldNative Commit;
            internal Page(Step next, string text, Approval import = null, FirstProfile newProfile = null, FirstProfile.HeldNative commit = null, string error = null)
            { Next = next; Text = text; Import = import; NewProfile = newProfile; Commit = commit; Error = error; }

            internal string Action => Next == Step.Inspect ? "Preview this save" :
                Next == Step.SetUpProfile ? "Set up this co-op profile" : Next == Step.Stage ? "Create private copy" : Next == Step.Deliver ? "Add copy to my worlds" :
                Next == Step.Activate ? "Activate this world" : "Show in my worlds";
        }

        // All locations are derived from independently supplied native/profile
        // roots, not from disk receipts, filenames obtained by enumeration or
        // copied private identity data.
        internal sealed partial class Source
        {
            private readonly string _nativeRoot, _primary, _configRoot, _ownerKey, _stageRoot, _ownedRoot;
            private readonly int _slot, _profile;
            private readonly Guid _owner;
            private readonly string _publicKey;
            private readonly byte[] _catalogBytes;
            private readonly bool _catalogAware;
            private readonly HostThisGameSourcePose _sourcePose;
            private readonly Guid _hostAttempt;

            private Source(int slot, int profile, string nativeRoot, string nativeSlot, string config,
                string ownerKey, Guid owner, string publicKey, string ownedRoot)
                : this(slot, profile, nativeRoot, nativeSlot, config, ownerKey, owner, publicKey, ownedRoot, false, null) { }

            private Source(int slot, int profile, string nativeRoot, string nativeSlot, string config,
                string ownerKey, Guid owner, string publicKey, string ownedRoot, bool catalogAware, byte[] catalogBytes, HostThisGameSourcePose sourcePose = null, Guid hostAttempt = default)
            {
                _catalogAware = catalogAware;
                _sourcePose = sourcePose; _hostAttempt = hostAttempt;
                _catalogBytes = (byte[])catalogBytes?.Clone();
                if (slot < CoopSettingsLogic.MinSaveSlot || slot > CoopSettingsLogic.MaxVanillaSaveSlot ||
                    !LocalInstanceSlot.IsValidSlot(profile) || owner == Guid.Empty)
                    throw new InvalidDataException("Select an ordinary Solo slot and an existing local co-op profile.");
                _slot = slot; _profile = profile; _owner = owner; _publicKey = publicKey;
                _nativeRoot = CanonicalRoot(nativeRoot); _configRoot = CanonicalRoot(config);
                _primary = Path.Combine(_nativeRoot, "slot" + Number(slot) + ".save");
                _ownerKey = Path.Combine(_configRoot, "SailwindCoop", LocalInstanceSlot.FormatSlotFileName("coop_identity.key", profile));
                _ownedRoot = Path.Combine(Path.GetDirectoryName(_ownerKey), "embedded-worlds");
                _stageRoot = Path.Combine(_configRoot, "solo-import-staging");
                if (!SamePath(_primary, nativeSlot) || !SamePath(_ownerKey, ownerKey) || !SamePath(_ownedRoot, ownedRoot))
                    throw new InvalidDataException("The selected Solo slot or co-op profile does not match the game.");
            }

            internal static Source FromMenu(int slot, LocalInstanceSlot.Lease lease, out FirstProfile setup, bool allowSetup = true, bool catalogAware = false, byte[] catalogBytes = null, HostThisGameOwnerPin ownerPin = null, HostThisGameSourcePose sourcePose = null, Guid hostAttempt = default)
            {
                setup = null;
                if (slot < CoopSettingsLogic.MinSaveSlot || slot > CoopSettingsLogic.MaxVanillaSaveSlot ||
                    !LocalInstanceSlot.IsActiveOwnerLease(lease))
                    throw new InvalidDataException("Select an ordinary Solo slot and the current local profile.");
                string config = CoopPaths.ProfileRoot;
                if (!EmbeddedOwnerProfile.TryReadForListing(config, out var owner, out bool missing, out string error))
                    throw new InvalidDataException(error);
                ownerPin?.RequireObserved(owner, missing);
                if (missing)
                {
                    if (!allowSetup) throw new InvalidDataException("This recovery code requires the original local co-op profile.");
                    setup = FirstProfile.Capture(slot, lease, config, UnityEngine.Application.persistentDataPath, SaveSlots.GetSlotSavePath(slot));
                    return null;
                }
                if (owner == null || !owner.IsHeld(config)) throw new InvalidDataException("The selected co-op profile changed. Open Host this game again.");
                return new Source(slot, lease.Slot, UnityEngine.Application.persistentDataPath, SaveSlots.GetSlotSavePath(slot),
                    config, owner.KeyPath, owner.PlayerId, owner.PublicKey, owner.WorldRoot, catalogAware, catalogBytes, sourcePose, hostAttempt);
            }

            private static string Number(int n) => n.ToString(System.Globalization.CultureInfo.InvariantCulture);
            internal static string CanonicalRoot(string path)
            {
                if (string.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path))
                    throw new InvalidDataException("The native slot and local profile directories must be available.");
                string canonical = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (!SamePath(canonical, path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)))
                    throw new InvalidDataException("A literal native slot and profile directory is required.");
                return canonical;
            }
            internal static bool SamePath(string exact, string observed) => !string.IsNullOrWhiteSpace(observed) &&
                Path.IsPathRooted(observed) && string.Equals(exact, observed.Replace(Path.AltDirectorySeparatorChar,
                    Path.DirectorySeparatorChar), EmbeddedLocalOwnerPin.PathComparison);

            private void CheckInputs()
            {
                if (!StoppedWorldPackProof.SupportsActivationVolume(_primary) || !StoppedWorldPackProof.SupportsActivationVolume(_ownerKey) ||
                    !StoppedWorldPackProof.SupportsActivationVolume(_stageRoot))
                    throw new PlatformNotSupportedException("Host this game requires local Windows NTFS storage.");
                // Do not create import roots under the native save directory,
                // or inside an unrelated identity/world directory.
                PreparedSoloWorldImport.RequireDistinctInputRoots(_stageRoot, _primary, _ownerKey);
                RequireSeparateWorlds(_nativeRoot, _ownedRoot);
                // Do not touch the private roots on inspection, not even to create them.
                EmbeddedOwnedWorld.RequireUnlinkedDirectory(_stageRoot, allowMissing: true);
                EmbeddedOwnedWorld.RequireUnlinkedDirectory(_ownedRoot, allowMissing: true);
                StoppedWorldPackPreparation.RequireIndependentStorageParent(_configRoot);
                StoppedWorldPackPreparation.RequireIndependentStorageParent(Path.GetDirectoryName(_ownerKey));
            }

            internal static void RequireSeparateWorlds(string native, string owned)
            {
                string nativePrefix = native + Path.DirectorySeparatorChar;
                string ownedPrefix = owned + Path.DirectorySeparatorChar;
                if (ownedPrefix.StartsWith(nativePrefix, EmbeddedLocalOwnerPin.PathComparison) ||
                    nativePrefix.StartsWith(ownedPrefix, EmbeddedLocalOwnerPin.PathComparison))
                    throw new InvalidDataException("Choose a local profile separate from the native save directory.");
            }

            private FileStream HoldOwner()
            {
                var key = PreparedSoloWorldImport.OpenPrimary(_ownerKey);
                try
                {
                    if (!EmbeddedLocalOwnerPin.ReadHeldPrimary(key).MatchesSelection(_ownerKey, _owner, _publicKey))
                        throw new InvalidDataException("The selected co-op identity changed. Preview the save again.");
                    return key;
                }
                catch { key.Dispose(); throw; }
            }

            private string SourceDigest()
            {
                using var native = PreparedSoloWorldImport.OpenPrimary(_primary);
                return PreparedSoloWorldImport.ReadSourceDigest(native);
            }

            private IDisposable HoldHomeFile()
            {
                if (_sourcePose?.Home != null) return _sourcePose.Home.OpenWitness(_primary);
                if (PlayerHomeSoloPin.Exists(_primary, _slot))
                    throw new InvalidDataException("This slot has a Player Home file. Load the slot with Player Home and choose Host this game to carry its houses.");
                return null;
            }

            internal Page Inspect(Func<bool> current)
            {
                Require(current); CheckInputs();
                using var homeFile = HoldHomeFile();
                using var owner = HoldOwner();
                string digest = SourceDigest();
                Guid id = PreparedSoloWorldImport.StageWorldId(_slot, _owner, digest, _hostAttempt);
                var a = new Approval(this, id, digest, StoppedWorldPackProof.PathPin(_primary));
                string stage = PreparedSoloWorldImport.ReservedStagePath(_stageRoot, id);
                string target = Path.Combine(_ownedRoot, id.ToString("N"));
                CheckpointWriter.RequireSoloImportPathBudget(stage);
                CheckpointWriter.RequireSoloImportPathBudget(target);
                CheckpointWriter.RequireSoloImportPathBudget(PreparedSoloWorldImport.ReservedStagePath(_ownedRoot, id));
                // Existence chooses which *confirmation* to offer. Every command
                // independently verifies the exact receipt and image before writing.
                bool staged = StoppedWorldPackProof.MarkerExists(_stageRoot, Path.GetFileName(stage));
                bool delivered = StoppedWorldPackProof.MarkerExists(_ownedRoot, Path.GetFileName(target));
                if (_hostAttempt != Guid.Empty && (staged || delivered))
                    throw new InvalidDataException("This fresh host attempt is already occupied. Nothing was replaced.");
                Require(current);
                string details = CoopSettingsLogic.FormatSaveSlot(_slot) + " to local co-op profile " + Number(_profile + 1) +
                    ". World " + id.ToString("N").Substring(0, 8) + ". ";
                if (delivered) return new Page(Step.Activate, details + "A destination already exists. Verify it and activate only this copy.", a);
                if (staged) return new Page(Step.Deliver, details + "A private stage already exists. Verify and add only this copy.", a);
                return new Page(Step.Stage, details + "Your Solo save stays untouched. Create a separate private copy?", a);
            }

            internal Page Advance(Page page, Func<bool> current)
            {
                Require(current);
                var a = page.Import;
                using var homeFile = HoldHomeFile();
                if (a == null || !ReferenceEquals(a.Selected, this)) throw new InvalidDataException("Confirm this exact Solo import.");
                // The exact primary path, actor AND public key accepted during
                // preview must remain pinned across the whole confirmed action.
                using var owner = HoldOwner();
                if (page.Next == Step.Stage)
                {
                    CheckInputs();
                    if (SourceDigest() != a.Digest)
                        throw new InvalidDataException("The Solo save changed after preview. Preview it again.");
                    // Only this explicit confirmation can create the two app-owned
                    // parent directories. The storage layer reserves the actual
                    // stage without replacing pre-existing content.
                    EnsureRoot(_stageRoot, current); EnsureRoot(_ownedRoot, current);
                    string name = "Solo " + CoopSettingsLogic.FormatSaveSlot(_slot);
                    using var planned = _sourcePose != null
                        ? PreparedSoloWorldImport.PrepareHostThisGame(_nativeRoot, _primary, _slot, _configRoot,
                            _profile, _owner, _stageRoot, name, _ownedRoot, current, _catalogBytes, _sourcePose, _hostAttempt)
                        : !_catalogAware
                        ? PreparedSoloWorldImport.PrepareForEmbedded(_nativeRoot, _primary, _slot, _configRoot,
                            _profile, _owner, _stageRoot, name, _ownedRoot, current)
                        : PreparedSoloWorldImport.PrepareForEmbeddedWithCatalog(_nativeRoot, _primary, _slot, _configRoot,
                            _profile, _owner, _stageRoot, name, _ownedRoot, current, _catalogBytes);
                    var p = planned.Preview;
                    if (p.WorldId != a.WorldId || p.SourceDigest != a.Digest || p.SourcePathPin != a.PathPin)
                        throw new InvalidDataException("The Solo save changed after preview. Preview it again.");
                    planned.Stage(p);
                    return new Page(Step.Deliver, "Private copy verified. Add it to this profile's worlds?", a);
                }
                if (page.Next != Step.Deliver && page.Next != Step.Activate)
                    throw new InvalidOperationException("There is no confirmed import action to run.");
                // The verified stage now owns the input: neither delivery nor
                // activation needs to re-read (or lock) the original Solo slot.
                using var next = PreparedSoloWorldDelivery.Prepare(PreparedSoloWorldImport.ReservedStagePath(_stageRoot, a.WorldId),
                    _ownedRoot, a.WorldId, a.Digest, a.PathPin, _ownerKey, current);
                if (next.Preview.Owner != _owner) throw new InvalidDataException("The import recipient changed.");
                if (page.Next == Step.Deliver)
                {
                    next.Deliver(next.Preview);
                    return new Page(Step.Activate, "Copy delivered. Activate this world for ordinary Continue?", a);
                }
                next.Activate(next.Preview);
                if (_hostAttempt != Guid.Empty) next.TryRetireCompletedHostStage();
                return new Page(Step.Done, "World ready. Select Continue when you want to host. No server has started.", a);
            }

            private static void EnsureRoot(string directory, Func<bool> current)
            {
                Require(current);
                StoppedWorldPackPreparation.RequireIndependentStorageParent(Path.GetDirectoryName(directory));
                EmbeddedOwnedWorld.RequireUnlinkedDirectory(directory, allowMissing: true);
                Require(current);
                Directory.CreateDirectory(directory);
                StoppedWorldPackPreparation.RequireIndependentStorageParent(directory);
            }

            private static void Require(Func<bool> current)
            {
                if (current == null || !current()) throw new InvalidDataException("The slot or profile changed. Open Host this game again.");
            }
        }

        internal sealed class Approval
        {
            internal readonly Source Selected;
            internal readonly Guid WorldId;
            internal readonly string Digest, PathPin;
            internal Approval(Source selected, Guid world, string digest, string pathPin)
            { Selected = selected; WorldId = world; Digest = digest; PathPin = pathPin; }
        }

        private readonly LocalInstanceSlot.Lease _lease;
        private readonly Func<bool> _selectionCurrent;
        private readonly byte[] _catalogBytes;
        private readonly bool _catalogAware;
        private readonly HostThisGameOwnerPin _ownerPin;
        private readonly HostThisGameSourcePose _sourcePose;
        private readonly Guid _hostAttempt;
        private volatile bool _closed;
        private static int _workerInUse;
        private Task<Page> _pending;
        internal Page Current { get; private set; }
        internal int Slot { get; private set; }
        internal bool Busy => _pending != null;
        internal static bool OperationInFlight => Volatile.Read(ref _workerInUse) != 0;
        internal HostPreviewSoloImport(LocalInstanceSlot.Lease lease, Func<bool> selectionCurrent, int initialSlot)
            : this(lease, selectionCurrent, initialSlot, false, null, null) { }

        // Catalog authority is supplied only by the explicit T08 operation, captured in the loaded
        // game. The worker never inspects Unity templates or guesses policy from saved prefab IDs.
        internal HostPreviewSoloImport(LocalInstanceSlot.Lease lease, Func<bool> selectionCurrent, int initialSlot,
            HostThisGameOwnerPin ownerPin, byte[] catalogBytes)
            : this(lease, selectionCurrent, initialSlot, true, catalogBytes,
                ownerPin ?? throw new ArgumentNullException(nameof(ownerPin))) { }

        internal HostPreviewSoloImport(LocalInstanceSlot.Lease lease, Func<bool> selectionCurrent, int initialSlot,
            HostThisGameOwnerPin ownerPin, byte[] catalogBytes, HostThisGameSourcePose sourcePose)
            : this(lease, selectionCurrent, initialSlot, true, catalogBytes,
                ownerPin ?? throw new ArgumentNullException(nameof(ownerPin)), sourcePose ?? throw new ArgumentNullException(nameof(sourcePose))) { }

        private HostPreviewSoloImport(LocalInstanceSlot.Lease lease, Func<bool> selectionCurrent, int initialSlot,
            bool catalogAware, byte[] catalogBytes, HostThisGameOwnerPin ownerPin, HostThisGameSourcePose sourcePose = null)
        {
            _lease = lease; _selectionCurrent = selectionCurrent;
            _ownerPin = ownerPin;
            _sourcePose = sourcePose;
            _hostAttempt = sourcePose?.Prefabs != null && sourcePose.Prefabs.HostAttempt != Guid.Empty
                ? sourcePose.Prefabs.HostAttempt
                : sourcePose != null ? Guid.NewGuid() : Guid.Empty;
            _catalogAware = catalogAware;
            _catalogBytes = (byte[])catalogBytes?.Clone();
            Slot = initialSlot >= CoopSettingsLogic.MinSaveSlot && initialSlot <= CoopSettingsLogic.MaxVanillaSaveSlot
                ? initialSlot : CoopSettingsLogic.MinSaveSlot;
            Current = new Page(Step.Inspect, "Choose a Solo save to preview. Nothing will be written.");
        }

        private bool Live() => !_closed && _selectionCurrent();
        internal void Close()
        {
            if (_closed) return;
            _closed = true;
            var task = _pending;
            // A dismissed menu is not polled again. Release any held read that
            // returns from the worker without ever running its key-only commit.
            if (task != null) task.ContinueWith(finished =>
            {
                if (finished.Status == TaskStatus.RanToCompletion) finished.Result.Commit?.Dispose();
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
        internal void NextSlot(Page shown)
        {
            if (_closed || Busy || !ReferenceEquals(shown, Current) || shown.Next != Step.Inspect) return;
            RecoveryNotice = null;
            Slot = Slot == CoopSettingsLogic.MaxVanillaSaveSlot ? CoopSettingsLogic.MinSaveSlot : Slot + 1;
            Current = new Page(Step.Inspect, "Preview this Solo save before importing.");
        }

        internal void Confirm(Page shown) => Dispatch(shown, null);

        private void Dispatch(Page shown, ResumeCode recover)
        {
            if (shown == null || Busy || _closed || !_selectionCurrent() || !ReferenceEquals(shown, Current) ||
                shown.Next == Step.Done || (recover != null && shown.Next != Step.Inspect)) return;
            RecoveryNotice = null;
            // A closed page can still be releasing a large held input. Never
            // allow reopening the menu to queue more unbounded background jobs.
            if (Interlocked.CompareExchange(ref _workerInUse, 1, 0) != 0)
            {
                const string reason = "Another Solo operation is finishing. Try again shortly.";
                Current = new Page(shown.Next, reason, shown.Import, shown.NewProfile, error: reason);
                return;
            }
            bool queued = false;
            try
            {
                bool prepareKey = shown.Next == Step.SetUpProfile;
                if (prepareKey && shown.NewProfile == null) throw new InvalidDataException("Reopen the selected profile setup.");
                FirstProfile setup = null;
                var source = shown.Next == Step.Inspect ? Source.FromMenu(Slot, _lease, out setup, allowSetup: recover == null, catalogAware: _catalogAware, catalogBytes: _catalogBytes, ownerPin: _ownerPin, sourcePose: _sourcePose, hostAttempt: _hostAttempt) : shown.Import?.Selected;
                LiveFleetSlots.Capture();
                _pending = Task.Run(() =>
                {
                    try
                    {
                        if (recover != null) return source.Recover(recover, Live);
                        if (prepareKey) return shown.NewProfile.PrepareCommitOnWorker(Live);
                        if (setup != null) return setup.PreviewOnWorker(Live);
                        return shown.Next == Step.Inspect ? source.Inspect(Live) : source.Advance(shown, Live);
                    }
                    catch (Exception ex) { return Failure(ex); }
                    finally { Interlocked.Exchange(ref _workerInUse, 0); }
                });
                queued = true;
            }
            catch (Exception ex) { Current = Failure(ex); }
            finally { if (!queued) Interlocked.Exchange(ref _workerInUse, 0); }
        }

        internal void Poll()
        {
            var task = _pending;
            if (task == null || !task.IsCompleted) return;
            _pending = null;
            var result = task.GetAwaiter().GetResult();
            using (result.Commit)
            {
                if (_closed) return;
                if (result.Commit == null) { Current = result; return; }
                try
                {
                    // Only the result of the user's prior explicit setup click
                    // carries custody. Poll never starts an import or creates a world.
                    var created = result.NewProfile.ConfirmOnMainThread(result.Commit, Slot, _lease, Live);
                    _ownerPin?.AcceptCreated(created.KeyPath, created.PlayerId, created.PublicKey);
                    Current = new Page(Step.Inspect, "Local profile ready. Preview the Solo save again. No world was created or started.");
                }
                catch (Exception ex) { Current = Failure(ex); }
            }
        }
        private static Page Failure(Exception ex) => new Page(Step.Inspect, "Import not confirmed: " + ex.Message, error: ex.Message);
    }
}
#endif