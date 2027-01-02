using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldDatabase
    {
        // Runtime policy, never serialized as part of the item table. Replay must first reconstruct
        // historical facts, including items from a mod that the operator has since removed.
        internal WorldPrefabAuthority PrefabAuthority;
        internal bool AllowsPrefab(int id) => PrefabAuthority?.IsAllowed(id) ?? VanillaItemCatalog.Items.ContainsKey(id);
    }

    internal sealed class WorldPrefabAuthority
    {
        internal const string Key = "world:allowed_prefabs:v1";
        internal static bool IsReserved(string key) => string.Equals(key, Key, StringComparison.OrdinalIgnoreCase);
        private static readonly StringComparer Guids = StringComparer.OrdinalIgnoreCase;
        // Exact audited release, never a GUID-only or version-independent assertion.
        // Sail Collision Fix 1.1.3: SHA256 2BCDD00CBE277772B99AE0FFD82AFD693C8C61CD6CD4C9E5E8775BE0AF5DD523.
        // Awake binds three booleans and installs three fixed ShipyardSailColChecker hooks.
        // All branches, constructors, references and resources were checked; no item registration.
        private static readonly HashSet<string> AuditedNonItemBuilds = new HashSet<string>(Guids)
        {
            "com.nandbrew.sailcollisionfix@1.1.3",
        };
        private sealed class Snapshot
        {
            internal string Version;
            internal ulong Digest;
            internal ushort[] Slots;
            internal bool Matches(ClientPrefabGroup group) => Digest == (group?.CatalogDigest ?? 0) &&
                Slots.SequenceEqual(group?.PrefabIndices ?? Array.Empty<ushort>());
        }

        private readonly WorldDatabase _db;
        private readonly Dictionary<string, string> _required = new Dictionary<string, string>(Guids);
        private readonly Dictionary<string, Snapshot> _known = new Dictionary<string, Snapshot>(Guids);
        private readonly HashSet<int> _explicit = new HashSet<int>(), _allowed = new HashSet<int>();
        private readonly Dictionary<int, string> _contentOwners = new Dictionary<int, string>();
        private readonly HashSet<string> _contentMods = new HashSet<string>(Guids);
        private readonly HashSet<string> _sharedOnly = new HashSet<string>(Guids);
        private readonly Dictionary<string, string> _qualifiedNativeRequirements = new Dictionary<string, string>(Guids);
        private readonly HashSet<string> _confirmedNonItems = new HashSet<string>(Guids);
        private readonly Dictionary<string, string> _emptyConflicts = new Dictionary<string, string>(Guids);
        private readonly bool _invalidDeclaration;
        private bool _embeddedSlotConflict;
        private readonly HashSet<int> _overrideSlots = new HashSet<int>();
        private readonly bool _embedded, _pinFirst;
        internal HashSet<uint> Hidden = new HashSet<uint>();
        private bool FirstPinOwner(ModCapabilityEntry cap, ModRegistrationRecord[] registrations) =>
            _pinFirst && !_embedded && !_contentMods.Contains(cap.Guid) &&
            !ServerModCompatCoordinator.IsNonRequirableClientExcludedGuid(cap.Guid) &&
            !ServerModCompatCoordinator.IsKnownOptionalInventory(cap, registrations);
        internal bool NeedsSidecar(ModCapabilityEntry[] capabilities, ModRegistrationRecord[] registrations,
            List<ModRegistrationRecord> plannedPins = null) =>
            !_embedded && !_db.Sidecars.ContainsKey(Key) && (_required.Count > 0 ||
            (_pinFirst && plannedPins?.Exists(p => p.PrefabFingerprint != 0 &&
                p.Requirement == ModRequirementPolicy.WorldCritical && !_contentMods.Contains(p.ModGuid)) == true) ||
            (_pinFirst && ServerModCompatCoordinator.NormalizeCapabilities(capabilities, out _, out var caps, out _) &&
                caps.Any(c => FirstPinOwner(c, registrations))));
        internal IEnumerable<int> ExtraSlots => _allowed;
        internal bool IsCatalogComplete => _embedded || (!_pinFirst && _required.Keys.All(_known.ContainsKey));

        private string EmptyCatalogBlocker(string guid, string expected, string version, IEnumerable<ModCapabilityEntry> livePlugins)
        {
            if (_emptyConflicts.TryGetValue(guid, out string reason)) return reason;
            if (version.Length == 0) return "unknown plugin version";
            if ((expected.Length != 0 && !Guids.Equals(expected, version)) ||
                livePlugins.Any(p => Guids.Equals(p?.Guid?.Trim(), guid) && !Guids.Equals(p.Version?.Trim(), version)))
                return "conflicting plugin version";
            string spec = guid + "@" + version;
            return _confirmedNonItems.Contains(spec) || AuditedNonItemBuilds.Contains(spec) ? null : "empty catalog may still register items";
        }

        // A declaration is evidence for quarantine only. It never grants a slot,
        // completes a catalog, or prevents later registration.
        internal bool CanQuarantine(Action<string> log, IEnumerable<ModCapabilityEntry> livePlugins)
        {
            if (_invalidDeclaration) log("[Prefabs] WARNING Ignored invalid ConfirmedNonItemMods entry. Expected guid@version.");
            // Startup buffers a limited number of messages. Keep every blocking owner in one diagnostic.
            var blockers = new List<string>();
            var confirmed = new List<string>();
            var audited = new List<string>();
            if (_pinFirst && !_embedded) blockers.Add("waiting for first mod inventory pin");
            foreach (var pair in _required)
            {
                string guid = pair.Key;
                if (!_known.TryGetValue(guid, out var snapshot))
                {
                    blockers.Add(guid + " " + pair.Value + " (waiting for catalog)");
                    continue;
                }
                string spec = guid + "@" + snapshot.Version;
                if (snapshot.Slots.Length != 0)
                {
                    if (_confirmedNonItems.Contains(spec))
                        log("[Prefabs] WARNING " + spec + " reports item slots despite ConfirmedNonItemMods. Using its verified catalog.");
                    if (AuditedNonItemBuilds.Contains(spec))
                        log("[Prefabs] WARNING " + spec + " reports item slots despite the built-in non-item audit. Using its verified catalog.");
                    continue;
                }
                string reason = EmptyCatalogBlocker(guid, pair.Value, snapshot.Version, livePlugins);
                if (reason == null)
                {
                    if (_confirmedNonItems.Contains(spec)) confirmed.Add(spec);
                    if (AuditedNonItemBuilds.Contains(spec)) audited.Add(spec);
                }
                else blockers.Add(spec + " (" + reason + ")");
            }
            if (blockers.Count != 0) log("[Prefabs] Holding unknown items. " + string.Join(", ", blockers) + ".");
            if (confirmed.Count != 0) log("[Prefabs] ConfirmedNonItemMods permits empty catalogs for " + string.Join(", ", confirmed) + ".");
            if (audited.Count != 0) log("[Prefabs] Built-in non-item audit permits empty catalogs for " + string.Join(", ", audited) + ".");
            return IsCatalogComplete && blockers.Count == 0;
        }

        internal bool IsAllowed(int slot) => VanillaItemCatalog.Items.ContainsKey(slot) || _allowed.Contains(slot);
        internal bool Unknown(ItemRecord item) => IsCatalogComplete && item.Placement != ItemPlacementKind.Tombstone &&
            !IsAllowed(item.PrefabIndex);

        internal WorldPrefabAuthority(WorldDatabase db, ServerConfig config, ItemCatalogService items,
            WorldContentCatalog content, ServerModCompatCoordinator compat, ServerModCatalogSnapshot catalog)
        {
            _db = db;
            foreach (string spec in config.ConfirmedNonItemMods ?? new List<string>())
            {
                if (ServerConfig.ValidNonItemSpec(spec)) _confirmedNonItems.Add(spec);
                else _invalidDeclaration = true;
            }
            _embedded = config.EmbeddedPrefabs != null;
            _pinFirst = config.PinFirstClientMods && compat?.HasPinnedCapabilities != true;
            if (items != null)
            {
                _explicit.UnionWith(items.ExplicitPrefabs);
                foreach (int id in items.ExplicitPrefabs)
                    if (!VanillaItemCatalog.Items.ContainsKey(id) && content?.Prefabs.ContainsKey(id) != true)
                        _overrideSlots.Add(id);
            }
            if (content != null)
            {
                foreach (var package in content.Mods.Values) _contentMods.Add(package.Registration.ModGuid);
                foreach (var pair in content.Prefabs)
                {
                    _explicit.Add(pair.Key);
                    _contentOwners[pair.Key] = pair.Value.Mod.Registration.ModGuid;
                }
            }
            _allowed.UnionWith(_explicit);

            void Require(string guid, string version, bool shared = false)
            {
                if (string.IsNullOrWhiteSpace(guid) || ServerModCompatCoordinator.IsNonRequirableClientExcludedGuid(guid)) return;
                guid = guid.Trim();
                if (_contentMods.Contains(guid)) return;
                if (shared && !ServerModCompatCoordinator.IsWorldCriticalOrFeatureMod(guid)) _sharedOnly.Add(guid);
                else _sharedOnly.Remove(guid);
                version = version?.Trim() ?? "";
                if (_required.TryGetValue(guid, out string prior) && prior.Length != 0)
                {
                    if (version.Length == 0) return;
                    if (!Guids.Equals(prior, version)) _emptyConflicts[guid] = "conflicting required versions";
                }
                _required[guid] = version;
            }
            if (config.AutoRequireSharedClientMods && catalog != null)
                foreach (var entry in catalog.Entries)
                    foreach (var plugin in entry?.Plugins ?? Array.Empty<ModPlugin>()) Require(plugin?.Guid, plugin?.Version, shared: true);
            if (config.PinFirstClientMods && compat != null)
                foreach (var cap in compat.GetPinnedCapabilitiesSnapshot()) Require(cap.Guid, cap.Version);
            foreach (string spec in config.RequiredModGuids ?? new List<string>())
            {
                if (string.IsNullOrWhiteSpace(spec)) continue;
                ServerModCompatCoordinator.ParseRequiredSpec(spec, out string guid, out string version);
                if (NativeContentAdmission.ReadMapQualifier(version, out uint map, out string registered))
                {
                    _emptyConflicts[guid] = "native item map";
                    if (map != 0) _qualifiedNativeRequirements[guid] = registered;
                    version = null; // API version is applied separately below.
                }
                Require(guid, version);
            }
            if (compat != null)
                foreach (var api in compat.PersistentPrefabPins())
                {
                    _emptyConflicts[api.ModGuid] = "persistent prefab pin";
                    Require(api.ModGuid, _required.ContainsKey(api.ModGuid) ? null : api.ModVersion);
                }

            // A qualified map speaks the registered API version, not the
            // plugin DLL version. Keep it independent of config ordering and
            // inventory pins; ordinary GUID@version is evaluated separately.
            foreach (var pair in _qualifiedNativeRequirements)
                if (_required.ContainsKey(pair.Key)) _required[pair.Key] = pair.Value;

            void AddManagedSlots()
            {
                _emptyConflicts[ModConsumable.ModGuid] = "known item slots";
                _emptyConflicts[KemyNavigationWire.Guid] = "known item slots";
                if (_required.ContainsKey(ModConsumable.ModGuid))
                    for (int id = ModConsumable.FirstBox; ModConsumable.IsPrefab(id); id++) _allowed.Add(id);
                if (_required.ContainsKey(KemyNavigationWire.Guid))
                    for (int id = KemyNavigationWire.FirstPrefab; id <= KemyNavigationWire.LastPrefab; id++) _allowed.Add(id);
            }
            AddManagedSlots();

            if (_embedded)
            {
                foreach (var group in config.EmbeddedPrefabs)
                {
                    _required.TryGetValue(group.OwnerGuid, out string version);
                    _required[group.OwnerGuid] = version ?? "";
                    Add(group.OwnerGuid, version, group);
                }
                foreach (var pair in _required)
                    if (!_known.ContainsKey(pair.Key)) Add(pair.Key, pair.Value, null);
            }
            if (db.Sidecars.TryGetValue(Key, out var bytes))
            {
                try { Read(bytes); }
                catch (Exception ex) when (ex is IOException || ex is InvalidDataException || ex is ArgumentException || ex is FormatException)
                {
                    // This is a cache, not the item ledger. Discard partial grants before
                    // admitting anyone and learn the required owners again.
                    CacheProblem = ex.Message;
                    if (_embedded) return;
                    _known.Clear();
                    _allowed.Clear();
                    _allowed.UnionWith(_explicit);
                    AddManagedSlots();
                }
            }
        }

        internal string CacheProblem { get; }

        private void Add(string guid, string version, ClientPrefabGroup group)
        {
            var snapshot = new Snapshot { Version = version ?? "", Digest = group?.CatalogDigest ?? 0,
                Slots = group == null ? Array.Empty<ushort>() : (ushort[])group.PrefabIndices.Clone() };
            _known.Add(guid, snapshot);
            foreach (var id in snapshot.Slots) _allowed.Add(id);
        }

        // A newly exported pack has a trusted live directory and exact owner
        // requirements, not a network proposal. Save the mapping in generation one.
        internal void SeedVerifiedPackCatalog(ClientPrefabGroup[] groups)
        {
            foreach (var group in groups)
            {
                // ModRegistrationSpec permits an empty API version; it is still an
                // exact requirement when qualified by a nonzero native map.
                if (!_required.TryGetValue(group.OwnerGuid, out string version) ||
                    (string.IsNullOrEmpty(version) && !_qualifiedNativeRequirements.ContainsKey(group.OwnerGuid)) ||
                    _known.ContainsKey(group.OwnerGuid))
                    throw new InvalidDataException("Missing verified owner requirement for exported item catalog " + group.OwnerGuid);
                Add(group.OwnerGuid, version, group);
            }
        }

        private void Read(byte[] bytes)
        {
            using var reader = new BinaryReader(new MemoryStream(bytes, false));
            int count = reader.ReadInt32(), remaining = PrefabInventoryWire.MaxTotalPrefabs;
            if (count < 0 || count > ushort.MaxValue) throw new InvalidDataException("Invalid world prefab snapshot count.");
            var seen = new HashSet<ushort>();
            var owners = new HashSet<string>(Guids);
            for (int i = 0; i < count; i++)
            {
                string guid = reader.ReadString(), version = reader.ReadString();
                if (string.IsNullOrWhiteSpace(guid) || !owners.Add(guid))
                    throw new InvalidDataException("Invalid world prefab snapshot owner.");
                var group = new ClientPrefabGroup { CatalogDigest = reader.ReadUInt64() };
                int length = reader.ReadUInt16();
                if ((remaining -= length) < 0) throw new InvalidDataException("Invalid world prefab snapshot size.");
                group.PrefabIndices = new ushort[length];
                for (int j = 0; j < length; j++)
                {
                    ushort id = group.PrefabIndices[j] = reader.ReadUInt16();
                    if (id == 0 || VanillaItemCatalog.Items.ContainsKey(id) || !seen.Add(id) ||
                        (j > 0 && group.PrefabIndices[j - 1] >= id))
                        throw new InvalidDataException("Invalid world prefab snapshot slot.");
                }
                if (!_required.TryGetValue(guid, out string expected) || (expected.Length != 0 && !Guids.Equals(expected, version))) continue;
                if (!_embedded) Add(guid, version, group);
                else if (length != 0 && _known[guid].Slots.Length == 0)
                {
                    _emptyConflicts[guid] = "previously recorded item slots";
                    _embeddedSlotConflict = true;
                }
            }
            if (reader.BaseStream.Position != bytes.Length) throw new InvalidDataException("Trailing world prefab data.");
        }

        // A probe never changes the reference catalog. Only a fully validated join may learn new rows.
        internal bool CanLearnLateGroup(HelloExtMsg hello) => !_embedded && hello.ClientPrefabGroups.Any(group =>
            _known.TryGetValue(group.OwnerGuid, out var known) && known.Slots.Length == 0);

        internal string Evaluate(HelloExtMsg hello, List<string> prohibited, bool commit = false, bool learnLate = false)
        {
            var versions = new Dictionary<string, string>(Guids);
            var expected = new Dictionary<string, string>(_required, Guids);
            foreach (var api in hello.ClientModApis ?? Array.Empty<ModRegistrationRecord>())
                if (!string.IsNullOrWhiteSpace(api?.ModGuid)) versions[api.ModGuid.Trim()] = api.ModVersion ?? "";
            if (!ServerModCompatCoordinator.NormalizeCapabilities(hello.Capabilities, out var plugins, out var caps, out string error))
                return error;
            foreach (var cap in caps)
            {
                if (string.IsNullOrWhiteSpace(cap?.Guid)) continue;
                string guid = cap.Guid.Trim();
                string pluginVersion = cap.Version ?? "";
                if (!_qualifiedNativeRequirements.ContainsKey(guid)) versions[guid] = pluginVersion;
                if (!expected.ContainsKey(guid) && FirstPinOwner(cap, hello.ClientModApis)) expected[guid] = pluginVersion;
            }

            var reported = new Dictionary<string, ClientPrefabGroup>(Guids);
            var problems = new List<string>();
            string anonymous = null;
            foreach (var group in hello.ClientPrefabGroups)
            {
                string guid = group.OwnerGuid;
                reported.Add(guid, group);
                if (group.PrefabIndices.Any(id => VanillaItemCatalog.Items.ContainsKey(id)))
                    return "An item mod claimed a vanilla prefab slot.";
                bool conflict = group.PrefabIndices.Any(id => _contentOwners.TryGetValue(id, out string owner) &&
                    guid.Length != 0 && !Guids.Equals(owner, guid));
                if (!conflict && expected.ContainsKey(guid)) continue;
                if (!conflict && !_embedded && group.PrefabIndices.All(id => _explicit.Contains(id))) continue;
                string sample = "#" + group.PrefabIndices[0] + " (" + group.SampleItemName + ")";
                if (guid.Length == 0)
                    anonymous = "Unidentified item prefab " + sample + ". Disable the local item mod to join.";
                else
                {
                    if (prohibited != null && !prohibited.Contains(guid, Guids)) prohibited.Add(guid);
                    problems.Add("Client mod " + group.OwnerName + " (" + guid + ") adds item prefab " + sample +
                        " unavailable on this server. Disable it to join.");
                }
            }
            if (anonymous != null) problems.Add(anonymous);
            if (problems.Count != 0) return string.Join("\n", problems);
            // An operator override authorizes the ID but cannot install a template
            // on a joining client. Never hand a saved override to an empty directory.
            if (_overrideSlots.Count != 0 && !_embedded)
            {
                var missing = new HashSet<int>(_overrideSlots);
                foreach (var group in reported.Values)
                    foreach (int slot in group.PrefabIndices) missing.Remove(slot);
                if (missing.Count != 0)
                    foreach (var item in _db.Items.Values)
                        if (item != null && item.Placement != ItemPlacementKind.Tombstone &&
                            !Hidden.Contains(item.ItemId) && missing.Contains(item.PrefabIndex))
                            return "Missing server item prefab #" + item.PrefabIndex + ". Install its item mod before joining.";
            }
            var learn = new List<string>();
            foreach (var pair in expected)
            {
                string guid = pair.Key;
                reported.TryGetValue(guid, out var group);
                versions.TryGetValue(guid, out string version);
                // Sharing a HUD alone must not require it. A known nonempty snapshot
                // still has to match, as do all shared simulation mods.
                if (version == null && group == null && _sharedOnly.Contains(guid)) version = pair.Value;
                if (guid.Length != 0 && version == null && (group != null || !_embedded))
                    return "Missing server item catalog owner " + guid + (pair.Value.Length == 0 ? "" : " (" + pair.Value + ")") + ".";
                if (!_embedded && group != null && pair.Value.Length != 0 && !Guids.Equals(pair.Value, version))
                    return "Item prefab version mismatch for " + guid + " (expected " + pair.Value + ", client has " + version + ").";
                if (_known.TryGetValue(guid, out var known) &&
                    !(learnLate && !_embedded && group != null && known.Slots.Length == 0))
                {
                    // The configured/pinned version above and the Mod API's compatibility
                    // contract are authoritative. A GUID-only requirement may admit a
                    // compatible patch, but never a changed catalog or asset mapping.
                    if (!known.Matches(group))
                        return "Item prefab mismatch for " + guid + " (version, configuration or asset pack differs from the server world).";
                }
                else
                {
                    if (group != null && group.PrefabIndices.Any(id => _allowed.Contains(id) && !_explicit.Contains(id) &&
                        !(ModConsumable.IsPrefab(id) && Guids.Equals(guid, ModConsumable.ModGuid)) &&
                        !(KemyNavigationWire.IsPrefab(id) && Guids.Equals(guid, KemyNavigationWire.Guid))))
                        return "Item prefab slot conflict for " + guid + ".";
                    learn.Add(guid);
                }
            }
            if (_embedded || learn.Count == 0) return null;
            if (!_db.Sidecars.ContainsKey(Key) && !CheckpointWriter.HasSidecarRoom(_db, 1))
                return "Not enough checkpoint space for the world item catalog.";
            if (commit)
                foreach (string guid in learn)
                {
                    _required[guid] = expected[guid];
                    _known.Remove(guid);
                    reported.TryGetValue(guid, out var group);
                    string version = versions.TryGetValue(guid, out var reportedVersion) ? reportedVersion : expected[guid];
                    // A registration under a different GUID can satisfy admission, but
                    // its API version cannot attest to an empty plugin build.
                    if (group == null && !plugins.ContainsKey(guid) && !_qualifiedNativeRequirements.ContainsKey(guid) &&
                        !_sharedOnly.Contains(guid)) version = "";
                    Add(guid, version, group);
                }
            return null;
        }

        internal bool Save()
        {
            // A temporarily empty embedded directory cannot erase evidence of
            // slots for the same build. Its live allowlist never uses the cache.
            if (_embeddedSlotConflict) return false;
            // An Embedded owner supplies the reference directly. Anonymous groups are only
            // meaningful while this owner is present and must never authorize a dedicated slot.
            var entries = _known.Where(p => p.Key.Length != 0).OrderBy(p => p.Key, Guids).ToArray();
            if (entries.Length == 0) return _db.Sidecars.Remove(Key);
            if (_embedded && !_db.Sidecars.ContainsKey(Key) && !CheckpointWriter.HasSidecarRoom(_db, 1))
                return false; // No cache is necessary to admit the local owner.
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write(entries.Length);
            foreach (var pair in entries)
            {
                writer.Write(pair.Key);
                writer.Write(pair.Value.Version);
                writer.Write(pair.Value.Digest);
                writer.Write((ushort)pair.Value.Slots.Length);
                foreach (var slot in pair.Value.Slots) writer.Write(slot);
            }
            writer.Flush();
            byte[] next = stream.ToArray();
            if (_db.Sidecars.TryGetValue(Key, out var previous) && previous.SequenceEqual(next)) return false;
            if (!_db.Sidecars.ContainsKey(Key) && !CheckpointWriter.HasSidecarRoom(_db, 1))
                throw new InvalidOperationException("No checkpoint space for the world item catalog.");
            _db.Sidecars[Key] = next;
            return true;
        }
    }
}
