#if EMBEDDED_HOST
using System;
using System.IO;
using BepInEx;
using SailwindCoop.Sync;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Runtime
{
    internal sealed partial class HostPreviewSoloImport
    {
        // This approval is solely for the current co-op profile, never for a
        // world. After it returns, even the Solo slot must be previewed afresh.
        internal sealed class FirstProfile
        {
            private readonly int _slot;
            private readonly LocalInstanceSlot.Lease _lease;
            private readonly DedicatedClientSession _client;
            private readonly string _config, _native, _primary, _digest, _objectId;

            private FirstProfile(int slot, LocalInstanceSlot.Lease lease, DedicatedClientSession client,
                string config, string native, string primary, string digest = null, string objectId = null)
            {
                _slot = slot; _lease = lease; _client = client; _config = config; _native = native;
                _primary = primary; _digest = digest; _objectId = objectId;
            }

            internal static FirstProfile Capture(int slot, LocalInstanceSlot.Lease lease, string config, string native, string primary)
            {
                var client = CoopBehaviour.Instance?.Dedicated;
                if (!IdleWithoutActor(client)) throw new InvalidDataException("An idle, unused co-op profile is required.");
                config = Source.CanonicalRoot(config); native = Source.CanonicalRoot(native);
                return new FirstProfile(slot, lease, client, config, native, primary);
            }

            internal Page PreviewOnWorker(Func<bool> current)
            {
                if (current == null || !current()) throw new InvalidDataException("The selected co-op profile changed.");
                RequireFresh(_slot, _lease, _config, _native, _primary);
                using var ordinary = PreparedSoloWorldImport.OpenPrimary(_primary);
                string objectId = WindowsRegularReadHandle.NamedFileIdentity(ordinary.SafeFileHandle, _primary);
                string digest = PreparedSoloWorldImport.ReadSourceDigest(ordinary);
                if (!current()) throw new InvalidDataException("The selected co-op profile changed.");
                var pinned = new FirstProfile(_slot, _lease, _client, _config, _native, _primary, digest, objectId);
                return new Page(Step.SetUpProfile, "Create a new local co-op identity for this empty profile? Your Solo save stays untouched.", newProfile: pinned);
            }

            internal sealed class HeldNative : IDisposable
            {
                internal readonly FirstProfile Selected;
                private FileStream _stream;
                internal HeldNative(FirstProfile selected, FileStream stream) { Selected = selected; _stream = stream; }
                internal bool IsHeld(FirstProfile selected) => ReferenceEquals(Selected, selected) && _stream != null &&
                    WindowsRegularReadHandle.NamedFileIdentity(_stream.SafeFileHandle, selected._primary) == selected._objectId;
                public void Dispose() => System.Threading.Interlocked.Exchange(ref _stream, null)?.Dispose();
            }

            internal Page PrepareCommitOnWorker(Func<bool> current)
            {
                if (string.IsNullOrEmpty(_digest) || string.IsNullOrEmpty(_objectId) || current == null || !current())
                    throw new InvalidDataException("Preview this exact Solo save and profile again.");
                RequireFresh(_slot, _lease, _config, _native, _primary);
                var ordinary = PreparedSoloWorldImport.OpenPrimary(_primary);
                try
                {
                    if (WindowsRegularReadHandle.NamedFileIdentity(ordinary.SafeFileHandle, _primary) != _objectId ||
                        PreparedSoloWorldImport.ReadSourceDigest(ordinary) != _digest || !current())
                        throw new InvalidDataException("The selected Solo save changed after preview. Preview it again.");
                    // Ownership moves into Poll or dismissal. No game API on this worker.
                    return new Page(Step.SetUpProfile, "", newProfile: this, commit: new HeldNative(this, ordinary));
                }
                catch { ordinary.Dispose(); throw; }
            }

            private static bool IdleWithoutActor(DedicatedClientSession client) =>
                !IsolatedUnityQa.FixtureBuild && client != null && client.State == DedicatedClientState.Idle && client.PlayerId == Guid.Empty;

            // Read only; the M4 initializer repeats its independently guarded
            // key/reset/cached-identity checks under the exact process lease.
            internal static void RequireFresh(int slot, LocalInstanceSlot.Lease lease,
                string config, string native, string primary)
            {
                if (slot < CoopSettingsLogic.MinSaveSlot || slot > CoopSettingsLogic.MaxVanillaSaveSlot ||
                    !LocalInstanceSlot.IsActiveOwnerLease(lease) || SlotCharacterReset.HasPendingMarker(lease.LockPath))
                    throw new InvalidDataException("Local profile is unavailable or needs recovery.");
                config = Source.CanonicalRoot(config); native = Source.CanonicalRoot(native);
                string expected = Path.Combine(native, "slot" + slot.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".save");
                if (!Source.SamePath(expected, primary) || !StoppedWorldPackProof.SupportsActivationVolume(expected) ||
                    !StoppedWorldPackProof.SupportsActivationVolume(config))
                    throw new InvalidDataException("Choose an existing ordinary local Solo slot.");
                string keyDir = Path.Combine(config, "SailwindCoop");
                string key = Path.Combine(keyDir, LocalInstanceSlot.FormatSlotFileName("coop_identity.key", lease.Slot));
                PreparedSoloWorldImport.RequireDistinctInputRoots(Path.Combine(config, "solo-import-staging"), expected, key);
                Source.RequireSeparateWorlds(native, Path.Combine(keyDir, "embedded-worlds"));
                EmbeddedOwnedWorld.RequireUnlinkedDirectory(config, allowMissing: false);
                EmbeddedOwnedWorld.RequireUnlinkedDirectory(keyDir, allowMissing: true);
                StoppedWorldPackPreparation.RequireIndependentStorageParent(config);
                using var ordinary = PreparedSoloWorldImport.OpenPrimary(expected);
                if (ordinary.Length == 0) throw new InvalidDataException("This Solo slot is empty.");
                if (!EmbeddedOwnerProfile.TryReadForListing(config, out var owner, out bool missing, out string error))
                    throw new InvalidDataException(error);
                if (!missing || owner != null || !SlotCharacterReset.IsEmptyForNewOwner(keyDir, native, lease.Slot) ||
                    !LocalInstanceSlot.IsActiveOwnerLease(lease) || SlotCharacterReset.HasPendingMarker(lease.LockPath))
                    throw new InvalidDataException("This co-op profile is not empty. Recover its existing identity before importing.");
            }

            internal EmbeddedOwnerProfile ConfirmOnMainThread(HeldNative confirmed, int slot, LocalInstanceSlot.Lease lease, Func<bool> current)
            {
                if (confirmed == null || !confirmed.IsHeld(this) || current == null || !current() || slot != _slot || !ReferenceEquals(lease, _lease) ||
                    !ReferenceEquals(CoopBehaviour.Instance?.Dedicated, _client) || !IdleWithoutActor(_client) ||
                    !Source.SamePath(_config, Source.CanonicalRoot(CoopPaths.ProfileRoot)) ||
                    !Source.SamePath(_native, Source.CanonicalRoot(UnityEngine.Application.persistentDataPath)) ||
                    !Source.SamePath(_primary.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar), SaveSlots.GetSlotSavePath(slot)))
                    throw new InvalidDataException("The selected Solo slot or co-op profile changed. Preview it again.");
                RequireFresh(slot, _lease, _config, _native, _primary);
                if (!current() || !_client.TryPrepareExplicitNewOwnerProfile(out var ready, requireCreated: true, expectedLease: _lease) || ready == null ||
                    !ready.IsHeld(_config) || !current())
                    throw new InvalidDataException("The profile could not be prepared as a new local identity. Reopen its current state.");
                return ready;
            }
        }
    }
}
#endif