using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using LiteNetLib;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using ModCatalog = SailwindCoop.Sync.ModCatalog;

namespace SailwindCoop.WorldServer
{
    public sealed partial class ServerModCompatCoordinator
    {
        public bool TryGetPinnedCapabilities(out ModCapabilityEntry[] pinnedMods)
        {
            if (!_hasPinnedCaps)
            {
                pinnedMods = Array.Empty<ModCapabilityEntry>();
                return false;
            }
            pinnedMods = CloneCapabilities(_pinnedCaps);
            return true;
        }

        public ModCapabilityEntry[] GetPinnedCapabilities() => _hasPinnedCaps ? CloneCapabilities(_pinnedCaps) : Array.Empty<ModCapabilityEntry>();
        public ModCapabilityEntry[] GetPinnedCapabilitiesSnapshot() => GetPinnedCapabilities();

        public ModFeatures GetEffectiveModFeatures()
        {
            if (!_hasPinnedCaps) return ModFeatures.None;
            ModFeatures mask = ModFeatures.None;
            for (int i = 0; i < _pinnedCaps.Length; i++)
            {
                ModCapabilityEntry entry = _pinnedCaps[i];
                if (entry != null)
                    mask |= ModCapabilityMap.ClampClientFlags(entry.Guid, entry.FeatureFlags);
            }
            return mask;
        }

        /// <summary>
        /// Evaluates a joining client's <see cref="HelloExtMsg.Capabilities"/> against
        /// <see cref="ServerConfig.RequiredModGuids"/> and <see cref="ServerConfig.PinFirstClientMods"/>.
        /// </summary>
        internal ModRegistrationRecord[] PersistentPrefabPins()
        {
            lock (_modApiLock)
                return Array.FindAll(_pinnedModApis, row => ModConsumable.IsCompatible(row) ||
                    (row.PrefabFingerprint != 0 && (NativeContentAdmission.Legacy(row) || OpaqueNativePin(row) ||
                    ((row.Flags & PinFollowsConfigFlag) == 0 && row.Requirement == ModRequirementPolicy.WorldCritical))));
        }

        public ModRegistrationRecord[] GetPinnedModApisSnapshot()
        {
            lock (_modApiLock)
            {
                var copy = new List<ModRegistrationRecord>(_pinnedModApis.Length);
                foreach (var row in _pinnedModApis)
                {
                    var shown = row.Clone();
                    shown.Flags &= ~PinFollowsConfigFlag;
                    copy.Add(shown);
                }
                if (WorldContent != null)
                    foreach (var package in WorldContent.Mods.Values)
                        if (!copy.Exists(row => row.ModId == package.Registration.ModId))
                            copy.Add(package.Registration.Clone());
                return copy.ToArray();
            }
        }

        public bool EvaluateClientModApis(
            Guid playerId,
            ModRegistrationRecord[] clientModApis,
            ServerConfig config,
            ServerPluginHost plugins,
            bool commitSessionPins,
            out RejectReason reason,
            out string detail,
            out NegotiatedModApiEntry[] effectiveModApis,
            ModCapabilityEntry[] capabilities = null)
        {
            reason = RejectReason.None;
            detail = "";
            effectiveModApis = Array.Empty<NegotiatedModApiEntry>();

            ServerConfig cfg = config ?? _config;
            ModRegistrationRecord[] incoming = clientModApis ?? Array.Empty<ModRegistrationRecord>();
            if (incoming.Length > HelloExtMsg.MaxClientModApis)
            {
                reason = RejectReason.ModVersionMismatch;
                detail = "Too many registered mod APIs.";
                return false;
            }

            var incomingByGuid = new Dictionary<string, ModRegistrationRecord>(StringComparer.OrdinalIgnoreCase);
            var incomingById = new Dictionary<uint, ModRegistrationRecord>();
            var validatedList = new List<ModRegistrationRecord>(incoming.Length);

            for (int i = 0; i < incoming.Length; i++)
            {
                ModRegistrationRecord raw = incoming[i];
                if (raw == null)
                {
                    reason = RejectReason.ModVersionMismatch;
                    detail = "Null mod API registration entry.";
                    return false;
                }
                string guid = ModIdHasher.NormalizeGuid(raw.ModGuid);
                if (!ModIdHasher.IsValidModGuid(guid, allowReservedCoopPrefix: false))
                {
                    reason = RejectReason.ModVersionMismatch;
                    detail = "Invalid ModApi GUID: " + guid;
                    return false;
                }
                if (raw.SchemaVersion == 0)
                {
                    reason = RejectReason.ModVersionMismatch;
                    detail = "Invalid schema version 0 for mod API: " + guid;
                    return false;
                }
                uint expectedId = ModIdHasher.ComputeModId(guid);
                if (raw.ModId != expectedId)
                {
                    reason = RejectReason.ModVersionMismatch;
                    detail = "Mismatched ModId hash for mod API: " + guid;
                    return false;
                }
                if (expectedId == ModStateStore.SystemPeerDirectoryModId)
                {
                    reason = RejectReason.ModVersionMismatch;
                    detail = "Reserved ModId hash collision for mod API: " + guid;
                    return false;
                }
                if (incomingByGuid.ContainsKey(guid))
                {
                    reason = RejectReason.ModVersionMismatch;
                    detail = "Duplicate ModApi GUID in handshake: " + guid;
                    return false;
                }
                if (incomingById.TryGetValue(expectedId, out ModRegistrationRecord existingSameId))
                {
                    reason = RejectReason.ModVersionMismatch;
                    detail = $"ModId CRC-32 collision between '{guid}' and '{existingSameId.ModGuid}'.";
                    return false;
                }

                var clean = new ModRegistrationRecord
                {
                    ModGuid = guid,
                    DisplayName = ModIdHasher.SanitizeToken(raw.DisplayName, ModIdHasher.MaxDisplayNameChars),
                    ModVersion = ModIdHasher.SanitizeToken(raw.ModVersion, ModIdHasher.MaxModVersionChars),
                    ModId = expectedId,
                    SchemaVersion = raw.SchemaVersion,
                    Requirement = raw.Requirement,
                    ConfigFingerprint = raw.ConfigFingerprint,
                    PrefabFingerprint = raw.PrefabFingerprint,
                    Flags = raw.Flags,
                };
                incomingByGuid[guid] = clean;
                incomingById[expectedId] = clean;
                validatedList.Add(clean);
            }

            bool needsServerCrew = ((_db?.RequiredDurableFeatures ?? DurableWorldFeatures.None) & DurableWorldFeatures.VirtualCrewPayrollV1) != 0 &&
                VirtualCrewPayrollWire.HasVendor(capabilities);
            if (needsServerCrew && (!incomingById.TryGetValue(VirtualCrewPayrollWire.Mod, out var crewRow) || !VirtualCrewPayrollWire.Matches(crewRow, capabilities)))
            {
                reason=RejectReason.ModVersionMismatch;
                detail="This world pays Virtual Crew on the server. Update the co-op adapter and Virtual Crew 0.4.3, or join without Virtual Crew.";
                return false;
            }
            if (((_db?.RequiredDurableFeatures ?? DurableWorldFeatures.None) & DurableWorldFeatures.SealCrateV1) != 0 && HasBetterFishing(capabilities) &&
                (!SealCrateNativeReady || !ExactBetterFishing(capabilities) || !incomingById.TryGetValue(SealCrateWire.ModId,out var seal) || !SealCrateWire.IsCompatible(seal)))
            {
                reason=RejectReason.ModVersionMismatch;
                detail="This world uses atomic Better Fishing crate sealing. Update the co-op adapter before joining with Better Fishing.";
                return false;
            }

            bool HasPlayerHome() => Array.Exists(capabilities ?? Array.Empty<ModCapabilityEntry>(),
                x => string.Equals(x?.Guid, PlayerHomeDeed.Vendor, StringComparison.OrdinalIgnoreCase));
            bool CompatibleDeeds(ModRegistrationRecord row) => row?.ModId == PlayerHomeDeed.Mod &&
                string.Equals(row.ModGuid, PlayerHomeDeed.Adapter, StringComparison.Ordinal) && row.SchemaVersion == PlayerHomeDeed.Schema &&
                (row.Flags & (PlayerHomeDeed.Flag | ModWorldOperationWire.RegistrationFlag)) == (PlayerHomeDeed.Flag | ModWorldOperationWire.RegistrationFlag) &&
                !SynchronizesItself(incoming, PlayerHomeDeed.Vendor) && HasPlayerHome();
            // Even before the first deed, the old adapter would debit locally and only then
            // report an ownerless list. Stop that specific mismatched client before gameplay.
            if (HasPlayerHome() && !validatedList.Exists(CompatibleDeeds))
            {
                reason = RejectReason.ModVersionMismatch;
                detail = "This world stores Player Home deeds on the server. Update the co-op adapter before joining with Player Home.";
                return false;
            }

            bool CompatibleLureAdapter(ModRegistrationRecord row) => SwapLureNativeReady && SwapLureWire.IsCompatible(row) &&
                capabilities != null && Array.Exists(capabilities, cap => cap != null && cap.Guid == "com.raddude.betterfishing") &&
                _db?.RequiresNativeConsumption == true && (_db.RequiredDurableFeatures & DurableWorldFeatures.AtomicIntentV1) == 0;
            if (SwapLureWal.HasLiveCanonicalSlots(_db) && !validatedList.Exists(CompatibleLureAdapter))
            {
                reason = RejectReason.ModVersionMismatch;
                detail = "This world contains server-authoritative Better Fishing lures. Update Sailwind Co-op and install Better Fishing to join.";
                return false;
            }
            if (SwapLureWal.HasLiveDormantStockSlots(_db) && HasBetterFishing(capabilities) && !validatedList.Exists(CompatibleLureAdapter))
            {
                reason = RejectReason.ModVersionMismatch;
                detail = "This world has verified native hooks. Update the co-op adapter before joining with Better Fishing, or join without Better Fishing.";
                return false;
            }
            // This policy is based on canonical saved items, not the joining player's optional inventory.
            bool worldKemy = ConfigNames(cfg, KemyNavigationWire.Guid), worldFlares = ServerRequiresBoxedFlares(cfg);
            if (_db != null)
                foreach (var item in _db.Items.Values)
                {
                    if (item == null || item.Placement == ItemPlacementKind.Tombstone ||
                        (_db.PrefabAuthority != null && _db.PrefabAuthority.Hidden.Contains(item.ItemId))) continue;
                    worldKemy |= KemyNavigationWire.IsPrefab(item.PrefabIndex);
                    worldFlares |= ModConsumable.IsPrefab(item.PrefabIndex);
                    if (worldKemy && worldFlares) break;
                }
            bool currentSdk = NativeContentAdmission.Certified(capabilities);
            bool exactKemy = incomingById.TryGetValue(KemyNavigationWire.ModId, out var navigation) && KemyNavigationWire.Matches(navigation) &&
                Array.Exists(capabilities ?? Array.Empty<ModCapabilityEntry>(), c => c != null &&
                    string.Equals(c.Guid, KemyNavigationWire.Guid, StringComparison.OrdinalIgnoreCase));
            foreach (string spec in cfg.RequiredModGuids ?? new List<string>())
            {
                if (string.IsNullOrWhiteSpace(spec)) continue;
                ParseRequiredSpec(spec, out string guid, out string version);
                if (NativeContentAdmission.ReadMapQualifier(version, out uint expected, out string expectedVersion) &&
                    (!currentSdk || !incomingByGuid.TryGetValue(guid, out var declared) || !NativeContentAdmission.MatchesMap(declared, guid, expected, expectedVersion)))
                {
                    reason = RejectReason.ModVersionMismatch;
                    detail = "The imported world requires the verified native item catalog for " + guid + ". Install the matching mod and reload its native templates.";
                    return false;
                }
            }
            var statuses = new ModWorldStatus[validatedList.Count];
            lock (_modApiLock)
            {
                if (worldKemy && !exactKemy)
                {
                    reason = RejectReason.ModVersionMismatch;
                    detail = "This world requires Kemy's Navigation Tools. Install the matching Inclinometer.dll and navigation_suite_assets and reload the three navigation item templates.";
                    return false;
                }
                if (worldFlares && (!incomingById.TryGetValue(ModConsumable.ModId, out var stock) || !NativeContentAdmission.LiveFlares(stock)))
                {
                    reason = RejectReason.ModVersionMismatch;
                    detail = "This world requires Signal Flares and all eight bound supply templates. Update Sailwind Co-op and reload the matching mod.";
                    return false;
                }
                if (!incomingByGuid.ContainsKey(ModConsumable.ModGuid) &&
                    !ValidateSignalFlaresRegistration(worldFlares, incomingByGuid, capabilities, out detail))
                {
                    reason = RejectReason.ModVersionMismatch;
                    return false;
                }

                foreach (var row in validatedList)
                    if ((row.Flags & ModConsumable.WorldContentRegistrationFlag) != 0 && !IsWorldContentRegistration(row))
                    {
                        reason = RejectReason.ModVersionMismatch;
                        detail = FormatRequiredModProblem("World Content package not approved by the operator's catalog", row);
                        return false;
                    }

                if (WorldContent != null)
                {
                    foreach (var package in WorldContent.Mods.Values)
                        if (!incomingByGuid.TryGetValue(package.Registration.ModGuid, out var row) || !package.Matches(row))
                        {
                            reason = RejectReason.ModVersionMismatch;
                            detail = FormatRequiredModProblem("Missing or incompatible World Content catalog package", package.Registration);
                            return false;
                        }
                }

                // 1. Mods the server assigned. The first accepted registration is the reference for everyone else.
                List<ModRegistrationRecord> pins = CurrentPins(playerId, cfg, incomingByGuid);
                var pinnedByGuid = new Dictionary<string, ModRegistrationRecord>(pins.Count, StringComparer.OrdinalIgnoreCase);
                foreach (ModRegistrationRecord p in pins)
                {
                    pinnedByGuid[p.ModGuid] = p;
                    if (incomingById.TryGetValue(p.ModId, out ModRegistrationRecord collide) &&
                        !string.Equals(collide.ModGuid, p.ModGuid, StringComparison.OrdinalIgnoreCase))
                    {
                        reason = RejectReason.ModVersionMismatch;
                        detail = $"ModId hash collision with world mod '{p.ModGuid}' from '{collide.ModGuid}'.";
                        return false;
                    }

                    if (!incomingByGuid.TryGetValue(p.ModGuid, out ModRegistrationRecord c))
                    {
                        reason = RejectReason.ModVersionMismatch;
                        ModCapabilityEntry installed = SynchronizesItself(p) ? Array.Find(capabilities ?? Array.Empty<ModCapabilityEntry>(),
                            cap => string.Equals(cap?.Guid?.Trim(), p.ModGuid, StringComparison.OrdinalIgnoreCase)) : null;
                        detail = installed != null
                            ? DescribeSyncOwnerMismatch(p, p.ModGuid, installed.Version, playerSynchronizesItself: false)
                            : FormatRequiredModProblem("Missing required world mod", p);
                        return false;
                    }
                    if (OpaqueNativePin(p))
                    {
                        reason = RejectReason.ModVersionMismatch;
                        detail = FormatRequiredModProblem("Historical native catalog has no proven ID mapping; verify or migrate its saved IDs and explicitly release the old pin", p);
                        return false;
                    }
                    if (!ModRecordMatches(p, c, out string diffReason))
                    {
                        reason = RejectReason.ModVersionMismatch;
                        detail = diffReason;
                        return false;
                    }
                }

                // 2. Everything else joins; the status says whether it may touch the shared world.
                for (int i = 0; i < validatedList.Count; i++)
                {
                    ModRegistrationRecord c = validatedList[i];
                    bool running = IsRunByAnotherPlayer(playerId, c.ModId, out ModRegistrationRecord active);
                    if (running && !string.Equals(active.ModGuid, c.ModGuid, StringComparison.OrdinalIgnoreCase))
                    {
                        reason = RejectReason.ModVersionMismatch;
                        detail = $"ModId hash collision with active session mod '{active.ModGuid}'.";
                        return false;
                    }
                    bool adapterRuns = SynchronizesItself(c) && IsAdapterRunByAnotherPlayer(playerId, c.ModGuid);
                    statuses[i] = ModWorldPolicy.Resolve(pinnedByGuid.ContainsKey(c.ModGuid) || IsAssignedByServer(c, cfg) ||
                        (worldKemy && c.ModId == KemyNavigationWire.ModId) || (worldFlares && c.ModId == ModConsumable.ModId),
                        c.Requirement, !adapterRuns && (!running || ModRecordMatches(active, c, out _)));
                    // An optional mod may differ in features, but its shared bytes have only one schema.
                    // A dry-run never becomes a reference: only an admitted, active player or stored rows do.
                    if ((running && active.SchemaVersion != c.SchemaVersion) ||
                        (MatchesStateSchema != null && !MatchesStateSchema(c.ModId, c.SchemaVersion)))
                    {
                        if (statuses[i] == ModWorldStatus.Required)
                        {
                            reason = RejectReason.ModVersionMismatch;
                            detail = FormatRequiredModProblem("Schema mismatch with existing world state or active mod", c);
                            return false;
                        }
                        statuses[i] = ModWorldStatus.Inactive;
                    }
                    if(needsServerCrew&&c.ModId==VirtualCrewPayrollWire.Mod&&statuses[i]==ModWorldStatus.Inactive){reason=RejectReason.ModVersionMismatch;detail="This world requires the active server payroll adapter when using Virtual Crew.";return false;}
                    if (adapterRuns && statuses[i] == ModWorldStatus.Required)
                    {
                        reason = RejectReason.ModVersionMismatch;
                        detail = DescribeSyncOwnerMismatch(c, c.ModGuid, c.ModVersion, playerSynchronizesItself: true);
                        return false;
                    }
                    if (statuses[i] == ModWorldStatus.Required && c.ModId == KemyNavigationWire.ModId && !exactKemy)
                    {
                        reason = RejectReason.ModVersionMismatch;
                        detail = "The required Kemy's Navigation Tools catalog is missing or incompatible.";
                        return false;
                    }
                    if (statuses[i] == ModWorldStatus.Required && ((currentSdk && NativeContentAdmission.Legacy(c) && c.PrefabFingerprint == 0) ||
                        (NeedsNativeWitness(c) && (!currentSdk || (c.Flags & NativeContentAdmission.CatalogAware) == 0))))
                    {
                        reason = RejectReason.ModVersionMismatch;
                        detail = FormatRequiredModProblem("Cannot verify the exact native prefab catalog; update the client and bind its templates", c);
                        return false;
                    }
                    if (c.ModId == ModConsumable.ModId && statuses[i] != ModWorldStatus.Inactive &&
                        !ValidateSignalFlaresRegistration(worldFlares, incomingByGuid, capabilities, out detail))
                    {
                        reason = RejectReason.ModVersionMismatch;
                        return false;
                    }
                }

                // Plan the same pin set on dry-run and commit. The admission cut can create
                // one SMC3 (inventory and API pins share it), HAM2, and one NMC1 per new map.
                // Budget them together before any is written, not as independent one-slot tests.
                int firstNewPin = pins.Count;
                int newSlots = HammockSaveLedger.NeedsReservation(_db, capabilities) ? 1 : 0;
                for (int i = 0; i < validatedList.Count && pins.Count < HelloExtMsg.MaxClientModApis; i++)
                {
                    ModRegistrationRecord c = validatedList[i];
                    if (statuses[i] != ModWorldStatus.Required || pinnedByGuid.ContainsKey(c.ModGuid) || IsWorldContentRegistration(c)) continue;
                    ModRegistrationRecord pin = c.Clone();
                    pin.Flags &= ~PinFollowsConfigFlag;
                    if (ConfigNames(cfg, c.ModGuid)) pin.Flags |= PinFollowsConfigFlag;
                    pins.Add(pin);
                    if (NeedsNativeWitness(pin) && !_db.Sidecars.ContainsKey(NativeWitnessKey(pin.ModId))) newSlots++;
                }
                bool pinsChanged = !_hasPinnedModApis || pins.Count != firstNewPin || firstNewPin != _pinnedModApis.Length;
                if ((pinsChanged || (cfg.PinFirstClientMods && !_hasPinnedCaps)) && !_db.Sidecars.ContainsKey(SidecarPinnedCaps)) newSlots++;
                if (_db.PrefabAuthority?.NeedsSidecar(capabilities, incoming, pins) == true) newSlots++;
                if (newSlots > 0 && !CheckpointWriter.HasSidecarRoom(_db, newSlots))
                {
                    reason = RejectReason.SessionLocked;
                    detail = "Not enough checkpoint sidecar capacity for the joining client's mod requirements.";
                    return false;
                }

                if (commitSessionPins)
                {
                    for (int i = firstNewPin; i < pins.Count; i++)
                        if (NeedsNativeWitness(pins[i])) _db.Sidecars[NativeWitnessKey(pins[i].ModId)] = NativeWitness(pins[i]);
                    if (pinsChanged)
                    {
                        foreach (var old in _pinnedModApis)
                            if (old != null && !pins.Exists(p => p.ModId == old.ModId)) _db.Sidecars.Remove(NativeWitnessKey(old.ModId));
                        _pinnedModApis = pins.ToArray();
                        _hasPinnedModApis = true;
                        SavePinnedCapabilities();
                    }

                    if (playerId != Guid.Empty)
                    {
                        var active = new List<ModRegistrationRecord>(validatedList.Count);
                        for (int i = 0; i < validatedList.Count; i++)
                            if (statuses[i] != ModWorldStatus.Inactive) active.Add(validatedList[i]);
                        _activeSessionApis[playerId] = active.ToArray();
                        _activeAdapters[playerId] = AdapterMods(capabilities, incoming);
                    }
                }
            }
            var negotiated = new NegotiatedModApiEntry[validatedList.Count];
            for (int i = 0; i < validatedList.Count; i++)
            {
                ModRegistrationRecord c = validatedList[i];
                uint nFlags = ModWorldPolicy.ToFlags(statuses[i]);
                if (statuses[i] != ModWorldStatus.Inactive)
                {
                    if (plugins != null && plugins.HasEndpoint(c.ModId, out ushort epSchema) && epSchema == c.SchemaVersion)
                        nFlags |= 1u;
                    // Older protocol-143 builds can pin an arbitrary mod but cannot settle its purchases.
                    if (NativeContentAdmission.LiveFlares(c)) nFlags |= ModConsumable.NegotiatedFlag | NativeContentAdmission.LiveFlareStock;
                    if (currentSdk && NativeContentAdmission.Legacy(c) && c.PrefabFingerprint != 0) nFlags |= NativeContentAdmission.ExactLegacyMap;
                    if (c.ModId == KemyNavigationWire.ModId && exactKemy && statuses[i] == ModWorldStatus.Required)
                        nFlags |= KemyNavigationWire.Flag;
                    if (CompatibleLureAdapter(c)) nFlags |= SwapLureWire.Flag;
                    if (_db?.IsDurableCommandWorld==true && VirtualCrewPayrollWire.Matches(c,capabilities))
                        nFlags |= VirtualCrewPayrollWire.Flag | (c.Flags & VirtualCrewPayrollWire.GuestSaleFlag);
                    if (SealCrateNativeReady && SealCrateWire.IsCompatible(c) && ExactBetterFishing(capabilities) && _db?.RequiresNativeConsumption==true &&
                        (_db.RequiredDurableFeatures&DurableWorldFeatures.AtomicIntentV1)==0) nFlags |= SealCrateWire.Flag;

                    if (IsWorldContentRegistration(c)) nFlags |= ModConsumable.WorldContentNegotiatedFlag;
                    if ((c.Flags & ModScopeWire.ScopeAwareRegistration) != 0u) nFlags |= ModScopeWire.ScopesNegotiated;
                    // House deeds use a wallet and one state CAS, never native item consumption.
                    if (c.ModId != SealCrateWire.ModId && (c.ModId == PlayerHomeDeed.Mod ? CompatibleDeeds(c) && _db?.IsDurableCommandWorld == true : _db?.RequiresNativeConsumption == true) &&
                        (_db.RequiredDurableFeatures & DurableWorldFeatures.AtomicIntentV1) == 0 &&
                        (c.Flags & ModWorldOperationWire.RegistrationFlag) != 0u &&
                        (cfg?.RequireModWorldRecipes != true || RadKnifeWood.Matches(c) || HasModWorldRecipe?.Invoke(c.ModId, c.SchemaVersion) == true))
                        nFlags |= ModWorldOperationWire.NegotiatedFlag;
                }
                if ((nFlags & ModWorldOperationWire.NegotiatedFlag) != 0 && CompatibleDeeds(c))
                    nFlags |= PlayerHomeDeed.Flag;
                if ((nFlags & ModWorldOperationWire.NegotiatedFlag) != 0 && RadKnifeWood.Matches(c))
                    nFlags |= RadKnifeWood.Flag;
                negotiated[i] = new NegotiatedModApiEntry
                {
                    ModId = c.ModId,
                    SchemaVersion = c.SchemaVersion,
                    Requirement = c.Requirement,
                    NegotiatedFlags = nFlags,
                };
            }
            effectiveModApis = negotiated;
            return true;
        }

        public void OnSessionPeerDisconnected(Guid playerId)
        {
            lock (_modApiLock)
            {
                _activeSessionApis.Remove(playerId);
                _activeAdapters.Remove(playerId);
            }
        }

        private static bool ModRecordMatches(ModRegistrationRecord expected, ModRegistrationRecord actual, out string reason)
        {
            // First: the two kinds of synchronization usually differ in schema too, and this text names the cause.
            if (SynchronizesItself(expected) != SynchronizesItself(actual))
            {
                reason = DescribeSyncOwnerMismatch(expected, expected.ModGuid, actual.ModVersion, SynchronizesItself(actual));
                return false;
            }
            if (expected.Requirement != actual.Requirement)
            {
                reason = $"Requirement policy mismatch for {FormatModName(expected)}: server expects {expected.Requirement}, client uses {actual.Requirement}.";
                return false;
            }
            if (expected.SchemaVersion != actual.SchemaVersion)
            {
                reason = $"Schema mismatch for {FormatModName(expected)}: server uses schema v{expected.SchemaVersion}, client uses schema v{actual.SchemaVersion}.";
                return false;
            }
            if (expected.ModId == ModConsumable.ModId &&
                ModConsumable.IsCompatible(expected) && ModConsumable.IsCompatible(actual))
            {
                reason = "";
                return true;
            }
            if (expected.ConfigFingerprint != actual.ConfigFingerprint)
            {
                reason = $"Simulation config mismatch for {FormatModName(expected)}. Match the host/server config and rejoin.";
                return false;
            }
            if (expected.PrefabFingerprint != actual.PrefabFingerprint || (expected.PrefabFingerprint != 0 &&
                NativeContentAdmission.Legacy(expected) != NativeContentAdmission.Legacy(actual)))
            {
                reason = $"Prefab catalog mismatch for {FormatModName(expected)}. Verify matching mod versions; migrate an older native catalog explicitly before changing its mapping.";
                return false;
            }
            reason = "";
            return true;
        }

        private static string FormatRequiredModProblem(string prefix, ModRegistrationRecord rec)
            => prefix + ": " + FormatModName(rec) + ".";

        private static string FormatModName(ModRegistrationRecord rec)
        {
            string label = !string.IsNullOrEmpty(rec.DisplayName) ? rec.DisplayName : rec.ModGuid;
            string ver = !string.IsNullOrEmpty(rec.ModVersion) ? (" v" + rec.ModVersion) : "";
            return $"{label} ({rec.ModGuid}{ver}, schema {rec.SchemaVersion})";
        }

        internal static bool RequiresEo133Condition(ServerConfig config)
        {
            if (config?.RequiredModGuids == null) return false;
            foreach (string spec in config.RequiredModGuids)
            {
                if (string.IsNullOrWhiteSpace(spec)) continue;
                ParseRequiredSpec(spec, out string guid, out string version);
                if (string.Equals(guid, ModCatalog.EconomyOverhaulGuid, StringComparison.OrdinalIgnoreCase) &&
                    ModCatalog.IsEconomyOverhaul13OrNewer(version)) return true;
            }
            return false;
        }

        internal bool RequiresEconomyOverhaulAdapter(ServerConfig config)
        {
            var cfg = config ?? _config;
            if (cfg?.OwnerBoundFinancedCargo == true) return true;
            if (cfg?.RequiredModGuids != null)
                foreach (string spec in cfg.RequiredModGuids)
                {
                    if (string.IsNullOrWhiteSpace(spec)) continue;
                    ParseRequiredSpec(spec, out string guid, out _);
                    if (string.Equals(guid, CargoPriceGridProvider.EconomyOverhaulGuid, StringComparison.OrdinalIgnoreCase)) return true;
                }
            if (cfg?.PinFirstClientMods == true && _hasPinnedCaps)
                foreach (var cap in _pinnedCaps)
                    if (cap != null && string.Equals(cap.Guid, CargoPriceGridProvider.EconomyOverhaulGuid,
                        StringComparison.OrdinalIgnoreCase) && (cap.FeatureFlags & (ulong)ModFeatures.SharedMarkets) != 0)
                        return true;
            return false;
        }

        // Admission reports the first error. The manifest needs every independently disallowed
        // extra, even when a missing requirement or a different extra is reported first.
        internal List<string> FindProhibitedClientMods(HelloExtMsg hello, ServerConfig cfg)
        {
            var extras = new List<string>();
            var pinned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (cfg.PinFirstClientMods && _hasPinnedCaps)
                foreach (var pin in _pinnedCaps) pinned.Add(pin.Guid);

            // An unapproved World Content registration can also mean a wrong version of a
            // required package. Only consider absent packages with an actual client plugin.
            var unapproved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in hello.ClientModApis ?? Array.Empty<ModRegistrationRecord>())
                if (row != null && (row.Flags & ModConsumable.WorldContentRegistrationFlag) != 0 && row.SchemaVersion != 0 &&
                    ModIdHasher.IsValidModGuid(ModIdHasher.NormalizeGuid(row.ModGuid), allowReservedCoopPrefix: false) &&
                    WorldContent?.Mods.ContainsKey(row.ModId) != true && row.ModId == ModIdHasher.ComputeModId(row.ModGuid))
                    unapproved.Add(ModIdHasher.NormalizeGuid(row.ModGuid));

            if (!NormalizeCapabilities(hello.Capabilities, out _, out var normalized, out _)) return extras;
            foreach (var cap in normalized)
            {
                string guid = cap?.Guid?.Trim();
                if (string.IsNullOrEmpty(guid) || pinned.Contains(guid) || NativeContentAdmission.SdkIdentity(guid)) continue;
                if (unapproved.Contains(guid) ||
                    (!cfg.AllowUnsupportedDedicatedMods && UnsupportedClientMod(hello, guid, out _)) ||
                    (cfg.PinFirstClientMods && _hasPinnedCaps && IsSimulationExtra(guid, cap.FeatureFlags)))
                {
                    if (!ConfigNames(cfg, guid) && !(cfg.OwnerBoundFinancedCargo &&
                        string.Equals(guid, ModCatalog.EconomyOverhaulGuid, StringComparison.OrdinalIgnoreCase))) extras.Add(guid);
                }
            }
            return extras;
        }

        private static bool UnsupportedClientMod(HelloExtMsg hello, string guid, out string name) =>
            TryGetUnsupportedDedicatedModName(guid, out name) && !SynchronizesItself(hello.ClientModApis, guid);

        private static bool IsSimulationExtra(string guid, ulong flags) =>
            WorldCriticalGuids.Contains(guid) || flags != 0UL;

        public bool EvaluateCapabilities(
            HelloExtMsg hello,
            ServerConfig config,
            out RejectReason reason,
            out string detail,
            out ModCapabilityEntry[] pinnedMods,
            bool commitPins = true)
        {
            ServerConfig cfg = config ?? _config;
            if (hello == null)
            {
                reason = RejectReason.ModVersionMismatch;
                detail = "Missing handshake capabilities.";
                pinnedMods = GetPinnedCapabilities();
                return false;
            }

            if (!NormalizeCapabilities(hello.Capabilities, out var clientMap, out var normalizedList, out string malformed))
            {
                reason = RejectReason.ModVersionMismatch;
                detail = malformed;
                pinnedMods = GetPinnedCapabilities();
                return false;
            }

            // Config/pins may be removed when an operator changes the mod set. They do
            // not migrate the layouts already entrusted to this world (including stored boats).
            if ((!clientMap.TryGetValue(ModCapabilityMap.ShipyardExpansionGuid, out var shipyard) ||
                 (shipyard.FeatureFlags & (ulong)ModFeatures.ShipyardExpansion) == 0 ||
                 SynchronizesItself(hello.ClientModApis, ModCapabilityMap.ShipyardExpansionGuid)) &&
                ShipyardRigContinuity.WorldNeedsAdapter(_db))
            {
                reason = RejectReason.ModVersionMismatch;
                detail = ShipyardRigContinuity.AdapterNeeded;
                pinnedMods = GetPinnedCapabilities();
                return false;
            }

            if (cfg.OwnerBoundFinancedCargo &&
                (!clientMap.TryGetValue(CargoPriceGridProvider.EconomyOverhaulGuid, out var finance) ||
                 !ModCatalog.SupportsEconomyAdapter(finance.Version) ||
                 ((ModFeatures)finance.FeatureFlags & LoanFeatures) != LoanFeatures))
            {
                reason = RejectReason.ModVersionMismatch;
                detail = "This world requires Economy Overhaul with shared markets and owner-bound cargo loans.";
                pinnedMods = GetPinnedCapabilities();
                return false;
            }

            const ModFeatures legacyPilot = ModFeatures.EoTraderFleet124 | ModFeatures.EoMarketContinuation124 |
                ModFeatures.AtomicCargoCredit124 | ModFeatures.EconomyNativeQuotes124 |
                ModFeatures.EconomyNativeCredit124 | ModFeatures.EconomyCreditPayoff124;
            if (clientMap.TryGetValue(CargoPriceGridProvider.EconomyOverhaulGuid, out var physical) &&
                ModCatalog.IsEconomyOverhaul13OrNewer(physical.Version) && (physical.FeatureFlags & (ulong)legacyPilot) != 0)
            {
                reason = RejectReason.ModVersionMismatch;
                detail = "Economy Overhaul 1.3+ cannot use the 1.2.4 native market, fleet or credit profiles.";
                pinnedMods = GetPinnedCapabilities();
                return false;
            }
            if (physical != null &&
                (physical.FeatureFlags & (ulong)(ModFeatures.EconomyCargoCondition124 | ModFeatures.EoTraderVisual124 | ModFeatures.EoTraderFleet124)) != 0 &&
                ((physical.FeatureFlags & (ulong)ModFeatures.EconomyOverhaul) == 0 ||
                 !ModCatalog.SupportsEconomyAdapter(physical.Version)))
            {
                reason = RejectReason.ModVersionMismatch;
                detail = "Cargo condition and trader visuals require Economy Overhaul. Native fleet persistence requires 1.2.4.";
                pinnedMods = GetPinnedCapabilities();
                return false;
            }

            if (RequiresEconomyOverhaulAdapter(cfg) &&
                (!clientMap.TryGetValue(CargoPriceGridProvider.EconomyOverhaulGuid, out var eo) ||
                    (eo.FeatureFlags & (ulong)ModFeatures.SharedMarkets) == 0))
            {
                reason = RejectReason.ModVersionMismatch;
                detail = "This world requires Economy Overhaul with the shared-market adapter active.";
                pinnedMods = GetPinnedCapabilities();
                return false;
            }

            HashSet<string> explicitlyRequired = null;
            if (cfg.RequiredModGuids != null && cfg.RequiredModGuids.Count > 0)
            {
                List<string> missingSpecs = null;
                List<string> mismatchSpecs = null;
                for (int i = 0; i < cfg.RequiredModGuids.Count; i++)
                {
                    string rawReq = cfg.RequiredModGuids[i];
                    if (string.IsNullOrWhiteSpace(rawReq)) continue;
                    ParseRequiredSpec(rawReq, out string reqGuid, out string reqVersion);
                    if (string.IsNullOrEmpty(reqGuid) || IsNonRequirableClientExcludedGuid(reqGuid)) continue;
                    (explicitlyRequired ?? (explicitlyRequired = new HashSet<string>(StringComparer.OrdinalIgnoreCase))).Add(reqGuid);

                    if (NativeContentAdmission.ReadMapQualifier(reqVersion, out uint expected, out string registeredVersion))
                    {
                        if (!NativeContentAdmission.Certified(hello.Capabilities) || !Array.Exists(hello.ClientModApis ?? Array.Empty<ModRegistrationRecord>(),
                            row => NativeContentAdmission.MatchesMap(row, reqGuid, expected, registeredVersion)))
                            (mismatchSpecs ?? (mismatchSpecs = new List<string>())).Add(reqGuid + " (imported native item catalog)");
                        continue;
                    }
                    if (!clientMap.TryGetValue(reqGuid, out ModCapabilityEntry clientEntry))
                    {
                        // A mod may register under a GUID other than its plugin's.
                        ModRegistrationRecord registered = Array.Find(hello.ClientModApis ?? Array.Empty<ModRegistrationRecord>(),
                            r => string.Equals(r?.ModGuid?.Trim(), reqGuid, StringComparison.OrdinalIgnoreCase));
                        if (registered != null) clientEntry = new ModCapabilityEntry { Guid = reqGuid, Version = registered.ModVersion ?? "" };
                    }
                    if (clientEntry == null)
                    {
                        (missingSpecs ?? (missingSpecs = new List<string>())).Add(
                            reqVersion != null ? $"{reqGuid} ({reqVersion})" : reqGuid);
                        continue;
                    }

                    if (reqVersion != null &&
                        !string.Equals(clientEntry.Version ?? "", reqVersion, StringComparison.OrdinalIgnoreCase))
                    {
                        (mismatchSpecs ?? (mismatchSpecs = new List<string>())).Add(
                            $"{reqGuid} (expected {reqVersion}, client has {clientEntry.Version})");
                    }
                }

                if ((missingSpecs != null && missingSpecs.Count > 0) || (mismatchSpecs != null && mismatchSpecs.Count > 0))
                {
                    var sb = new StringBuilder();
                    if (missingSpecs != null && missingSpecs.Count > 0)
                    {
                        sb.Append(missingSpecs.Count == 1 ? "Missing required mod: " : "Missing required mods: ")
                          .Append(string.Join(", ", missingSpecs))
                          .Append('.');
                    }
                    if (mismatchSpecs != null && mismatchSpecs.Count > 0)
                    {
                        if (sb.Length > 0) sb.Append(' ');
                        sb.Append(mismatchSpecs.Count == 1 ? "Mod version mismatch for " : "Mod version mismatches: ")
                          .Append(string.Join(", ", mismatchSpecs))
                          .Append('.');
                    }
                    reason = RejectReason.ModVersionMismatch;
                    detail = sb.ToString();
                    pinnedMods = GetPinnedCapabilities();
                    return false;
                }
            }

            if (RequiresEo133Condition(cfg) &&
                (physical == null || (physical.FeatureFlags & (ulong)ModFeatures.EconomyCargoCondition124) == 0))
            {
                reason = RejectReason.ModVersionMismatch;
                detail = "This world requires the Economy Overhaul 1.3+ cargo condition adapter. Update Sailwind Co-op and verify the EO release.";
                pinnedMods = GetPinnedCapabilities();
                return false;
            }

            if (!cfg.AllowUnsupportedDedicatedMods)
            {
                List<string> unsupported = null;
                for (int i = 0; i < normalizedList.Count; i++)
                {
                    ModCapabilityEntry entry = normalizedList[i];
                    if (entry == null || string.IsNullOrEmpty(entry.Guid)) continue;
                    if (explicitlyRequired != null && explicitlyRequired.Contains(entry.Guid)) continue;
                    if (UnsupportedClientMod(hello, entry.Guid, out string modName))
                        (unsupported ?? (unsupported = new List<string>())).Add(modName + " (" + entry.Guid + ")");
                }
                if (unsupported != null && unsupported.Count > 0)
                {
                    reason = RejectReason.ModVersionMismatch;
                    detail = (unsupported.Count == 1
                        ? "Unsupported mod on Dedicated server: "
                        : "Unsupported mods on Dedicated server: ") +
                        string.Join(", ", unsupported) +
                        ". Remove them to join this Dedicated world (or enable AllowUnsupportedDedicatedMods on the server).";
                    pinnedMods = GetPinnedCapabilities();
                    return false;
                }
            }

            if (cfg.PinFirstClientMods)
            {
                if (!_hasPinnedCaps)
                {
                    if (!_db.Sidecars.ContainsKey(SidecarPinnedCaps) && !CheckpointWriter.HasSidecarRoom(_db,1))
                    {
                        reason = RejectReason.SessionLocked;
                        detail = "Not enough checkpoint sidecar capacity for the joining client's mod inventory.";
                        pinnedMods = GetPinnedCapabilities();
                        return false;
                    }
                    if (commitPins)
                    {
                        // Filter only newly created inventory pins, not historical SMC3 records.
                        normalizedList.RemoveAll(entry => explicitlyRequired?.Contains(entry.Guid) != true &&
                            IsKnownOptionalInventory(entry, hello.ClientModApis));
                        _pinnedCaps = CloneCapabilities(normalizedList);
                        // Native cargo quote readiness is enforced by the pinned
                        // provider descriptor, not by an ordinary inventory pin.
                        ulong nonPinned = (ulong)(ModFeatures.EconomyCreditPayoff124 | ModFeatures.EconomyNativeQuotes124 | ModFeatures.EoMarketContinuation124 | ModFeatures.EconomyNativeCredit124);
                        nonPinned |= (ulong)(ModFeatures.ClimateWriterLease | ModFeatures.GalleyPotV1 | ModFeatures.CargoUnitReceiptV1 | ModFeatures.KeepsakesFireflyVisual);
                        if (!CargoCreditActive) nonPinned |= (ulong)ModFeatures.AtomicCargoCredit124;
                        foreach (var cap in _pinnedCaps) cap.FeatureFlags &= ~nonPinned;
                        _hasPinnedCaps = true;
                        SavePinnedCapabilities();
                    }
                }
                else
                {
                    if (!MatchesPinnedCapabilities(clientMap, normalizedList, out string mismatchDetail))
                    {
                        reason = RejectReason.ModVersionMismatch;
                        detail = mismatchDetail;
                        pinnedMods = GetPinnedCapabilities();
                        return false;
                    }
                }
            }

            reason = RejectReason.None;
            detail = "";
            pinnedMods = GetPinnedCapabilities();
            return true;
        }

        internal static bool IsKnownOptionalInventory(ModCapabilityEntry entry, ModRegistrationRecord[] registrations)
        {
            if (entry.FeatureFlags != 0UL || IsWorldCriticalOrFeatureMod(entry.Guid))
                return false;

            // This classification is owned by the server, not by an arbitrary ClientOptional
            // registration. Limit external mods to known releases with no shared simulation.
            const string herald = "com.pander33.sailwind.heraldchat";
            const string fireworks = "com.pander33.sailwind.newyearfireworks";
            bool isHerald = string.Equals(entry.Guid, herald, StringComparison.OrdinalIgnoreCase);
            bool isFireworks = string.Equals(entry.Guid, fireworks, StringComparison.OrdinalIgnoreCase);
            if (isHerald || isFireworks)
            {
                bool foundBase = false;
                bool hasAnyRegistration = false;
                foreach (var registration in registrations ?? Array.Empty<ModRegistrationRecord>())
                {
                    bool isBase = string.Equals(entry.Guid, registration?.ModGuid?.Trim(), StringComparison.OrdinalIgnoreCase);
                    if (!isBase && !(isHerald && string.Equals(ScopedPageMirrorWire.ModGuid,
                            registration?.ModGuid?.Trim(), StringComparison.OrdinalIgnoreCase)))
                        continue; // Required World Content has its own GUID and admission check.
                    hasAnyRegistration = true;
                    if (registration.Requirement != ModRequirementPolicy.ClientOptional || registration.SchemaVersion != 1 ||
                        registration.ConfigFingerprint != 0 || registration.PrefabFingerprint != 0 ||
                        registration.ModId != ModIdHasher.ComputeModId(registration.ModGuid))
                        return false;
                    foundBase |= isBase;
                }
                return !hasAnyRegistration || foundBase;
            }

            bool knownOptional =
                string.Equals(entry.Guid, ModCapabilityMap.HelmVrGuid, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(entry.Guid, "com.DogEggz.sailwind.freecameraandcollision", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(entry.Guid, "DogEggz.Moorlinefix", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(entry.Guid, "com.nandbrew.nandcommand", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(entry.Guid, "com.nandbrew.bettertables", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(entry.Guid, "com.skeptic043.sailwind.voyagerecorder", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(entry.Guid, "com.skeptic043.sailwind.newbeginnings", StringComparison.OrdinalIgnoreCase);
            if (!knownOptional) return false;

            // A joint installation may have a different contract. Do not waive pins
            // when the registration explicitly requires either kind of shared state.
            if (registrations != null)
                for (int i = 0; i < registrations.Length; i++)
                {
                    ModRegistrationRecord registration = registrations[i];
                    if (registration != null && registration.Requirement != ModRequirementPolicy.ClientOptional &&
                        string.Equals(entry.Guid, registration.ModGuid?.Trim(), StringComparison.OrdinalIgnoreCase))
                        return false;
                }
            return true;
        }

        private bool MatchesPinnedCapabilities(
            Dictionary<string, ModCapabilityEntry> clientMap,
            List<ModCapabilityEntry> clientList,
            out string detail)
        {
            var pinnedMap = new Dictionary<string, ModCapabilityEntry>(_pinnedCaps.Length, StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < _pinnedCaps.Length; i++)
            {
                ModCapabilityEntry p = _pinnedCaps[i];
                if (p == null || string.IsNullOrEmpty(p.Guid)) continue;
                pinnedMap[p.Guid] = p;

                if (!clientMap.TryGetValue(p.Guid, out ModCapabilityEntry c))
                {
                    detail = $"Missing pinned mod: {p.Guid} ({p.Version}).";
                    return false;
                }
                // Keep all authority recorded in the pin. New opt-in capability bits
                // are intersected with the pin on admission.
                bool isEconomyOverhaul = string.Equals(p.Guid, CargoPriceGridProvider.EconomyOverhaulGuid,
                    StringComparison.OrdinalIgnoreCase);
                ulong allowedExtras = 0;
                if (isEconomyOverhaul)
                    allowedExtras |= (ulong)(ModFeatures.DedicatedFinancedCargo124 | ModFeatures.EconomyCargoCondition124 | ModFeatures.EconomyOfficeActions124 |
                        ModFeatures.AtomicCargoCredit124 | ModFeatures.EconomyNativeQuotes124 | ModFeatures.EoMarketContinuation124 | ModFeatures.EconomyNativeCredit124);
                // Negotiate these adapters per peer. Visuals are cosmetic; the wage
                // receipt is a private optional route, not a requirement for older pins.
                ulong optionalFeatures = isEconomyOverhaul ? (ulong)(ModFeatures.EoTraderVisual124 | ModFeatures.EoTraderFleet124 | ModFeatures.EconomyCreditPayoff124 | ModFeatures.CargoUnitReceiptV1 | OfficeWagesReceipt.Feature) : 0;
                if (string.Equals(p.Guid, "com.dixiecapt.sailwind.betterstoves", StringComparison.OrdinalIgnoreCase))
                    optionalFeatures |= (ulong)ModFeatures.GalleyPotV1;
                if (string.Equals(p.Guid, "com.vikingdmike.adornosmod", StringComparison.OrdinalIgnoreCase))
                    optionalFeatures |= (ulong)ModFeatures.KeepsakesFireflyVisual;
                if (string.Equals(p.Guid, SailwindCoop.Sync.ModCatalog.ClimateGuid, StringComparison.OrdinalIgnoreCase))
                    optionalFeatures |= (ulong)ModFeatures.ClimateWriterLease;
                if (((c.FeatureFlags & p.FeatureFlags) | optionalFeatures) != (p.FeatureFlags | optionalFeatures) ||
                    ((c.FeatureFlags ^ p.FeatureFlags) & ~(allowedExtras | optionalFeatures)) != 0)
                {
                    detail = $"Pinned mod feature flags mismatch for {p.Guid}: expected 0x{p.FeatureFlags:X16}, client has 0x{c.FeatureFlags:X16}.";
                    return false;
                }
            }

            for (int i = 0; i < clientList.Count; i++)
            {
                ModCapabilityEntry c = clientList[i];
                if (pinnedMap.ContainsKey(c.Guid)) continue;
                if (IsSimulationExtra(c.Guid, c.FeatureFlags))
                {
                    detail = $"Extra incompatible mod not enabled on server: {c.Guid} ({c.Version}).";
                    return false;
                }
            }

            detail = "";
            return true;
        }

        // SMC3 snapshot shared by checkpoint persistence and the explicit startup migration.

        internal bool HasKnownQuarantinePins()=>!_db.Sidecars.TryGetValue(SidecarPinnedCaps,out var bytes)||EqualPinBytes(bytes,SerializePinnedCapabilities());

        private void SavePinnedCapabilities() => _db.Sidecars[SidecarPinnedCaps] = SerializePinnedCapabilities();

        private byte[] SerializePinnedCapabilities()
        {
            using var ms = new MemoryStream();
            using var w = new BinaryWriter(ms, Encoding.UTF8);
            w.Write(SidecarPinnedCapsMagicV3);
            w.Write(_hasPinnedCaps);
            w.Write(_pinnedCaps.Length);
            for (int i = 0; i < _pinnedCaps.Length; i++)
            {
                w.Write(_pinnedCaps[i].Guid ?? "");
                w.Write(_pinnedCaps[i].Version ?? "");
                w.Write(_pinnedCaps[i].FeatureFlags);
            }
            lock (_modApiLock)
            {
                w.Write(_hasPinnedModApis);
                w.Write(_pinnedModApis.Length);
                for (int i = 0; i < _pinnedModApis.Length; i++)
                {
                    ModRegistrationRecord m = _pinnedModApis[i];
                    w.Write(m.ModGuid ?? "");
                    w.Write(m.DisplayName ?? "");
                    w.Write(m.ModVersion ?? "");
                    w.Write(m.ModId);
                    w.Write(m.SchemaVersion);
                    w.Write((byte)m.Requirement);
                    w.Write(m.ConfigFingerprint);
                    w.Write(m.PrefabFingerprint);
                    w.Write(m.Flags);
                }
            }
            w.Flush();
            return ms.ToArray();
        }

        private void LoadPinnedCapabilities()
        {
            if (!_db.Sidecars.TryGetValue(SidecarPinnedCaps, out byte[] blob) || blob == null || blob.Length < 4)
                return;
            try
            {
                using var ms = new MemoryStream(blob, writable: false);
                using var r = new BinaryReader(ms, Encoding.UTF8);
                uint magic = r.ReadUInt32();
                if (magic != SidecarMagic && magic != SidecarPinnedCapsMagicV2 && magic != SidecarPinnedCapsMagicV3) return;
                bool isV2OrV3 = magic == SidecarPinnedCapsMagicV2 || magic == SidecarPinnedCapsMagicV3;
                bool isV3 = magic == SidecarPinnedCapsMagicV3;
                bool hasCaps = !isV3 || r.ReadBoolean();
                int count = ReadBoundedCount(r, HelloExtMsg.MaxCapabilities);
                var arr = new ModCapabilityEntry[count];
                for (int i = 0; i < count; i++)
                {
                    string guid = r.ReadString();
                    string version = r.ReadString();
                    ulong rawFlags = isV2OrV3 ? r.ReadUInt64() : r.ReadUInt32();
                    arr[i] = new ModCapabilityEntry
                    {
                        Guid = guid,
                        Version = version,
                        FeatureFlags = (ulong)ModCapabilityMap.ClampClientFlags(guid, rawFlags),
                    };
                }
                _pinnedCaps = arr;
                _hasPinnedCaps = hasCaps;

                if (isV3 && ms.Position < ms.Length)
                {
                    bool hasModApis = r.ReadBoolean();
                    int modApiCount = ReadBoundedCount(r, HelloExtMsg.MaxClientModApis);
                    var modArr = new ModRegistrationRecord[modApiCount];
                    for (int i = 0; i < modApiCount; i++)
                    {
                        string modGuid = r.ReadString();
                        string displayName = r.ReadString();
                        string modVersion = r.ReadString();
                        uint modId = r.ReadUInt32();
                        ushort schema = r.ReadUInt16();
                        byte reqRaw = r.ReadByte();
                        uint cfgFp = r.ReadUInt32();
                        uint prefabFp = r.ReadUInt32();
                        uint flags = r.ReadUInt32();
                        modArr[i] = new ModRegistrationRecord
                        {
                            ModGuid = modGuid,
                            DisplayName = displayName,
                            ModVersion = modVersion,
                            ModId = modId != 0u ? modId : (string.IsNullOrEmpty(modGuid) ? 1u : ModIdHasher.ComputeModId(modGuid)),
                            SchemaVersion = Math.Max((ushort)1, schema),
                            Requirement = reqRaw <= (byte)ModRequirementPolicy.WorldCritical ? (ModRequirementPolicy)reqRaw : ModRequirementPolicy.WorldCritical,
                            ConfigFingerprint = cfgFp,
                            PrefabFingerprint = prefabFp,
                            Flags = flags,
                        };
                    }
                    lock (_modApiLock)
                    {
                        _hasPinnedModApis = hasModApis;
                        _pinnedModApis = modArr;
                    }
                }
            }
            catch
            {
            }
        }


        internal static bool NormalizeCapabilities(
            ModCapabilityEntry[] raw,
            out Dictionary<string, ModCapabilityEntry> byGuid,
            out List<ModCapabilityEntry> list,
            out string error)
        {
            byGuid = new Dictionary<string, ModCapabilityEntry>(StringComparer.OrdinalIgnoreCase);
            list = new List<ModCapabilityEntry>();
            error = "";
            if (raw == null || raw.Length == 0) return true;
            if (raw.Length > HelloExtMsg.MaxCapabilities)
            {
                error = "Too many capabilities reported.";
                return false;
            }

            for (int i = 0; i < raw.Length; i++)
            {
                ModCapabilityEntry entry = raw[i];
                if (entry == null || string.IsNullOrWhiteSpace(entry.Guid)) continue;
                string guid = entry.Guid.Trim();
                if (NativeContentAdmission.SdkIdentity(guid)) continue; // runtime contract, not an installed mod
                if (guid.Length > 256)
                {
                    error = "Reported mod GUID exceeds length limit.";
                    return false;
                }
                string version = (entry.Version ?? "").Trim();
                ulong clampedFlags = (ulong)ModCapabilityMap.ClampClientFlags(guid, entry.FeatureFlags);
                var copy = new ModCapabilityEntry
                {
                    Guid = guid,
                    Version = version,
                    FeatureFlags = clampedFlags,
                };
                if (byGuid.TryGetValue(guid, out ModCapabilityEntry prev))
                {
                    if (!string.Equals(prev.Version, copy.Version, StringComparison.OrdinalIgnoreCase) ||
                        prev.FeatureFlags != copy.FeatureFlags)
                    {
                        error = $"Conflicting duplicate mod capability entry for {guid}.";
                        return false;
                    }
                    continue;
                }
                byGuid[guid] = copy;
                list.Add(copy);
            }

            list.Sort((a, b) => string.CompareOrdinal(a.Guid, b.Guid));
            return true;
        }

        internal static bool IsImportedNativeRequirement(string spec)
        {
            if (string.IsNullOrWhiteSpace(spec)) return false;
            ParseRequiredSpec(spec, out string guid, out string version);
            return string.Equals(guid, KemyNavigationWire.Guid, StringComparison.OrdinalIgnoreCase) ||
                NativeContentAdmission.ReadMapQualifier(version, out _, out _);
        }

        internal static void ParseRequiredSpec(string spec, out string guid, out string version)
        {
            string trimmed = spec.Trim();
            int split = trimmed.IndexOf('@');
            if (split < 0) split = trimmed.IndexOf('=');
            if (split > 0 && split + 1 < trimmed.Length)
            {
                guid = trimmed.Substring(0, split).Trim();
                version = trimmed.Substring(split + 1).Trim();
                if (string.IsNullOrEmpty(version)) version = null;
                return;
            }
            guid = trimmed;
            version = null;
        }

        private static ModCapabilityEntry[] CloneCapabilities(IReadOnlyList<ModCapabilityEntry> src)
        {
            if (src == null || src.Count == 0) return Array.Empty<ModCapabilityEntry>();
            var copy = new ModCapabilityEntry[src.Count];
            for (int i = 0; i < src.Count; i++)
            {
                ModCapabilityEntry e = src[i];
                copy[i] = new ModCapabilityEntry
                {
                    Guid = e?.Guid ?? "",
                    Version = e?.Version ?? "",
                    FeatureFlags = e != null ? e.FeatureFlags : 0UL,
                };
            }
            return copy;
        }


    }
}
