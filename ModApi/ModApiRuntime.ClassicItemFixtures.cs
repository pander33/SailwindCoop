using System;
using System.Collections.Generic;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using SailwindCoop.Sync;

namespace SailwindCoop.ModApi
{
    public static partial class CoopModApiBridgeEntry
    {
        public static bool DeclareClassicItemFixtures(string modGuid, uint prefabFingerprint, int[] prefabIndices) =>
            ModApiRuntime.DeclareClassicItemFixtures(modGuid, prefabFingerprint, prefabIndices);

        public static bool TryOpenClassicItemFixture(string modGuid, uint senderNetId, uint itemId,
            out Guid ticket, out uint revision, out bool nailed) =>
            ModApiRuntime.TryOpenClassicItemFixture(modGuid, senderNetId, itemId, out ticket, out revision, out nailed);

        public static bool TryApplyClassicItemFixture(string modGuid, uint senderNetId, Guid ticket,
            bool nailed, out uint revision) =>
            ModApiRuntime.TryApplyClassicItemFixture(modGuid, senderNetId, ticket, nailed, out revision);
    }

    internal static partial class ModApiRuntime
    {
        private const uint ClassicItemFixtureRegistration = 0x100u;

        // Only this optional capability is compared here. Preserve the existing
        // policy for all ordinary mod records and for Dedicated world content.
        internal static bool ClassicFixtureRowsMatch(ModRegistrationRecord local, ModRegistrationRecord remote)
        {
            uint a = local.Flags & ClassicItemFixtureRegistration;
            uint b = remote.Flags & ClassicItemFixtureRegistration;
            return a == b && (a == 0 || (local.Requirement == ModRequirementPolicy.WorldCritical &&
                remote.Requirement == ModRequirementPolicy.WorldCritical &&
                local.ConfigFingerprint != 0 && local.PrefabFingerprint != 0 &&
                string.Equals(local.ModVersion, remote.ModVersion, StringComparison.Ordinal)));
        }
        private sealed class ClassicFixtureRegistration
        {
            internal uint Fingerprint;
            internal readonly HashSet<int> Prefabs = new HashSet<int>();
        }

        private static readonly Dictionary<uint, ClassicFixtureRegistration> ClassicFixturePackages =
            new Dictionary<uint, ClassicFixtureRegistration>();

        internal static bool DeclareClassicItemFixtures(string guid, uint fingerprint, int[] prefabs)
        {
            if (_sessionActiveFlag || IsInSession || fingerprint == 0 || prefabs == null ||
                prefabs.Length == 0 || prefabs.Length > 64 || !TryGetModHandle(guid, out var mod) ||
                !(mod is ModHandle owner) || owner.Spec.Requirement != ModRequirementPolicy.WorldCritical ||
                owner.Spec.ConfigFingerprint == 0 || ClassicFixturePackages.ContainsKey(mod.ModId) ||
                ContentMods.ContainsKey(mod.ModId) ||
                (owner.Spec.PrefabFingerprint != 0 && owner.Spec.PrefabFingerprint != fingerprint))
                return false;
            var declaration = new ClassicFixtureRegistration { Fingerprint = fingerprint };
            foreach (int prefab in prefabs)
                if (prefab <= 0 || prefab > short.MaxValue || ModConsumable.IsPrefab(prefab) ||
                    !declaration.Prefabs.Add(prefab))
                    return false;
            ClassicFixturePackages.Add(mod.ModId, declaration);
            UpdatePrefabFingerprint(mod.ModId, fingerprint);
            return true;
        }

        private static bool TryClassicFixtureHost(string guid, uint sender, out CoopBehaviour coop,
            out uint modId, out HashSet<int> prefabs)
        {
            modId = 0;
            prefabs = null;
            coop = CoopBehaviour.Instance;
            if (coop == null) return false;
            if (!_sessionStartedEmitted || CurrentTopology != SessionTopology.LegacyP2P ||
                coop.Net?.Role != Role.Host || coop.Items?.BaselineReady != true ||
                !GameState.playing || GameState.currentlyLoading || coop.WorldGameplayPaused ||
                !TryGetModHandle(guid, out var mod) || !(mod is ModHandle handle) ||
                !ClassicFixturePackages.TryGetValue(mod.ModId, out var declaration) ||
                handle.Spec.PrefabFingerprint != declaration.Fingerprint || handle.Faults.IsTripped ||
                handle.Spec.Requirement != ModRequirementPolicy.WorldCritical || handle.Spec.ConfigFingerprint == 0 ||
                sender == 0)
                return false;

            if (sender != 1)
            {
                if (Array.IndexOf(coop.Net.ReadyClientIds(), sender) < 0 ||
                    !P2PRemotePeers.TryGetValue(sender, out var peer) || peer.Mods == null ||
                    !Array.Exists(peer.Mods, r => r != null && r.ModId == mod.ModId &&
                        string.Equals(r.ModGuid, handle.ModGuid, StringComparison.OrdinalIgnoreCase) &&
                        r.Requirement == ModRequirementPolicy.WorldCritical &&
                        r.SchemaVersion == handle.SchemaVersion && r.PrefabFingerprint == declaration.Fingerprint &&
                        r.ConfigFingerprint == handle.Spec.ConfigFingerprint &&
                        string.Equals(r.ModVersion, handle.Spec.ModVersion, StringComparison.Ordinal) &&
                        (r.Flags & ClassicItemFixtureRegistration) != 0u)) return false;
            }
            modId = mod.ModId;
            prefabs = declaration.Prefabs;
            return true;
        }

        internal static bool TryOpenClassicItemFixture(string guid, uint sender, uint itemId,
            out Guid ticket, out uint revision, out bool nailed)
        {
            ticket = Guid.Empty;
            revision = 0;
            nailed = false;
            return TryClassicFixtureHost(guid, sender, out var coop, out var mod, out var prefabs) &&
                coop.Items.TryOpenClassicFixture(mod, sender, itemId, prefabs, out ticket, out revision, out nailed);
        }

        internal static bool TryApplyClassicItemFixture(string guid, uint sender, Guid ticket, bool nailed,
            out uint revision)
        {
            revision = 0;
            return TryClassicFixtureHost(guid, sender, out var coop, out var mod, out var prefabs) &&
                coop.Items.TryApplyClassicFixture(mod, sender, ticket, prefabs, nailed, out revision);
        }

        private static uint ClassicFixtureFlags(ModHandle owner) =>
            ClassicFixturePackages.TryGetValue(owner.ModId, out var declaration) &&
            owner.Spec.PrefabFingerprint == declaration.Fingerprint && owner.Spec.Requirement == ModRequirementPolicy.WorldCritical
                ? ClassicItemFixtureRegistration : 0u;

        private static void ResetClassicItemFixtures()
        {
            var coop = CoopBehaviour.Instance;
            if (coop != null) coop.Items?.ResetClassicFixtureTickets();
        }
    }
}
