using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using LiteNetLib;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using UnityEngine;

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
        public ModRegistrationRecord[] GetPinnedModApisSnapshot()
        {
            lock (_modApiLock)
            {
                var copy = new List<ModRegistrationRecord>(_pinnedModApis.Length);
                foreach (var row in _pinnedModApis) copy.Add(row.Clone());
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
            out NegotiatedModApiEntry[] effectiveModApis)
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

            lock (_modApiLock)
            {
                if (!ValidateSignalFlaresRegistration(incomingByGuid, out detail))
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

                // 1. Check world-pinned ModApi entries first (WorldCritical, or SessionSymmetric when PinFirstClientMods is set)
                if (_hasPinnedModApis)
                {
                    var pinnedByGuid = new Dictionary<string, ModRegistrationRecord>(_pinnedModApis.Length, StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < _pinnedModApis.Length; i++)
                    {
                        ModRegistrationRecord p = _pinnedModApis[i];
                        if (p == null || string.IsNullOrEmpty(p.ModGuid)) continue;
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
                            detail = FormatRequiredModProblem("Missing required world mod", p);
                            return false;
                        }
                        if (!ModRecordMatches(p, c, out string diffReason))
                        {
                            reason = RejectReason.ModVersionMismatch;
                            detail = diffReason;
                            return false;
                        }
                    }

                    // Reject extra WorldCritical or SessionSymmetric mods once world pins have been established (including 0-mod vanilla baseline)
                    for (int i = 0; i < validatedList.Count; i++)
                    {
                        ModRegistrationRecord c = validatedList[i];
                        if (pinnedByGuid.ContainsKey(c.ModGuid) || IsWorldContentRegistration(c)) continue;
                        if (c.Requirement == ModRequirementPolicy.WorldCritical ||
                            (cfg != null && cfg.PinFirstClientMods && c.Requirement == ModRequirementPolicy.SessionSymmetric))
                        {
                            reason = RejectReason.ModVersionMismatch;
                            detail = FormatRequiredModProblem("Extra incompatible mod not enabled on server", c);
                            return false;
                        }
                    }
                }

                // 2. Check live active-session symmetric cohort when at least one other peer is already in session
                bool hasOtherOnlinePeers = _activeSessionPeers.Count > (_activeSessionPeers.Contains(playerId) ? 1 : 0);
                if (hasOtherOnlinePeers)
                {
                    foreach (var kv in _activeSessionSymmetricApis)
                    {
                        ModRegistrationRecord expected = kv.Value;
                        if (!incomingByGuid.TryGetValue(expected.ModGuid, out ModRegistrationRecord c))
                        {
                            reason = RejectReason.ModVersionMismatch;
                            detail = FormatRequiredModProblem("Missing required session mod", expected);
                            return false;
                        }
                        if (!ModRecordMatches(expected, c, out string diffReason))
                        {
                            reason = RejectReason.ModVersionMismatch;
                            detail = diffReason;
                            return false;
                        }
                    }
                    for (int i = 0; i < validatedList.Count; i++)
                    {
                        ModRegistrationRecord c = validatedList[i];
                        if (_activeSessionSymmetricGuidById.TryGetValue(c.ModId, out string g) &&
                            !string.Equals(g, c.ModGuid, StringComparison.OrdinalIgnoreCase))
                        {
                            reason = RejectReason.ModVersionMismatch;
                            detail = $"ModId hash collision with active session mod '{g}'.";
                            return false;
                        }
                        if (c.Requirement == ModRequirementPolicy.SessionSymmetric &&
                            !_activeSessionSymmetricApis.ContainsKey(c.ModId))
                        {
                            reason = RejectReason.ModVersionMismatch;
                            detail = FormatRequiredModProblem("Extra session-symmetric mod not active in session", c);
                            return false;
                        }
                    }
                }

                if (commitSessionPins)
                {
                    if (playerId != Guid.Empty)
                        _activeSessionPeers.Add(playerId);

                    if (!_hasPinnedModApis)
                    {
                        var toPin = new List<ModRegistrationRecord>();
                        for (int i = 0; i < validatedList.Count; i++)
                        {
                            ModRegistrationRecord c = validatedList[i];
                            if (c.Requirement == ModRequirementPolicy.WorldCritical ||
                                (cfg != null && cfg.PinFirstClientMods && c.Requirement == ModRequirementPolicy.SessionSymmetric))
                                toPin.Add(c.Clone());
                        }
                        _pinnedModApis = toPin.ToArray();
                        _hasPinnedModApis = true;
                        SavePinnedCapabilities();
                    }

                    if (!hasOtherOnlinePeers)
                    {
                        _activeSessionSymmetricApis.Clear();
                        _activeSessionSymmetricGuidById.Clear();
                        for (int i = 0; i < validatedList.Count; i++)
                        {
                            ModRegistrationRecord c = validatedList[i];
                            if (c.Requirement == ModRequirementPolicy.SessionSymmetric ||
                                c.Requirement == ModRequirementPolicy.WorldCritical)
                            {
                                _activeSessionSymmetricApis[c.ModId] = c.Clone();
                                _activeSessionSymmetricGuidById[c.ModId] = c.ModGuid;
                            }
                        }
                    }
                }
            }

            var negotiated = new NegotiatedModApiEntry[validatedList.Count];
            for (int i = 0; i < validatedList.Count; i++)
            {
                ModRegistrationRecord c = validatedList[i];
                uint nFlags = 0u;
                if (plugins != null && plugins.HasEndpoint(c.ModId, out ushort epSchema) && epSchema == c.SchemaVersion)
                    nFlags |= 1u;
                // Older protocol-143 builds can pin an arbitrary mod but cannot settle its purchases.
                if (ModConsumable.IsCompatible(c)) nFlags |= ModConsumable.NegotiatedFlag;
                if (IsWorldContentRegistration(c)) nFlags |= ModConsumable.WorldContentNegotiatedFlag;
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
                if (playerId != Guid.Empty)
                    _activeSessionPeers.Remove(playerId);
                if (_activeSessionPeers.Count == 0)
                {
                    _activeSessionSymmetricApis.Clear();
                    _activeSessionSymmetricGuidById.Clear();
                }
            }
        }

        private static bool ModRecordMatches(ModRegistrationRecord expected, ModRegistrationRecord actual, out string reason)
        {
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
            if (expected.ConfigFingerprint != actual.ConfigFingerprint)
            {
                reason = $"Simulation config mismatch for {FormatModName(expected)}. Match the host/server config and rejoin.";
                return false;
            }
            if (expected.PrefabFingerprint != actual.PrefabFingerprint)
            {
                reason = $"Prefab catalog mismatch for {FormatModName(expected)}. Verify matching mod versions.";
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

            if (cfg.OwnerBoundFinancedCargo &&
                (!clientMap.TryGetValue(CargoPriceGridProvider.EconomyOverhaulGuid, out var finance) ||
                 finance.Version != CargoPriceGridProvider.EconomyOverhaulVersion ||
                 ((ModFeatures)finance.FeatureFlags & LoanFeatures) != LoanFeatures))
            {
                reason = RejectReason.ModVersionMismatch;
                detail = "This world requires Economy Overhaul 1.2.4 with shared markets and owner-bound cargo loans.";
                pinnedMods = GetPinnedCapabilities();
                return false;
            }

            if (clientMap.TryGetValue(CargoPriceGridProvider.EconomyOverhaulGuid, out var physical) &&
                (physical.FeatureFlags & (ulong)(ModFeatures.EconomyCargoCondition124 | ModFeatures.EoTraderVisual124 | ModFeatures.EoTraderFleet124)) != 0 &&
                ((physical.FeatureFlags & (ulong)ModFeatures.EconomyOverhaul) == 0 ||
                 (physical.Version != "1.2.4" && physical.Version != "1.2.4.0")))
            {
                reason = RejectReason.ModVersionMismatch;
                detail = "Cargo condition and trader synchronization require Economy Overhaul 1.2.4.";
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

                    if (!clientMap.TryGetValue(reqGuid, out ModCapabilityEntry clientEntry))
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

            if (!cfg.AllowUnsupportedDedicatedMods)
            {
                List<string> unsupported = null;
                for (int i = 0; i < normalizedList.Count; i++)
                {
                    ModCapabilityEntry entry = normalizedList[i];
                    if (entry == null || string.IsNullOrEmpty(entry.Guid)) continue;
                    if (explicitlyRequired != null && explicitlyRequired.Contains(entry.Guid)) continue;
                    if (TryGetUnsupportedDedicatedModName(entry.Guid, out string modName))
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
                    if (commitPins)
                    {
                        // Filter only newly created inventory pins, not historical SMC3 records.
                        normalizedList.RemoveAll(entry => explicitlyRequired?.Contains(entry.Guid) != true &&
                            IsKnownOptionalInventory(entry, hello.ClientModApis));
                        _pinnedCaps = CloneCapabilities(normalizedList);
                        // Native cargo quote readiness is enforced by the pinned
                        // provider descriptor, not by an ordinary inventory pin.
                        ulong nonPinned = (ulong)(ModFeatures.EconomyCreditPayoff124 | ModFeatures.EconomyNativeQuotes124 | ModFeatures.EoMarketContinuation124 | ModFeatures.EconomyNativeCredit124);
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

        private static bool IsKnownOptionalInventory(ModCapabilityEntry entry, ModRegistrationRecord[] registrations)
        {
            if (entry.FeatureFlags != 0UL || IsWorldCriticalOrFeatureMod(entry.Guid))
                return false;

            // This classification is owned by the server, not by an arbitrary ClientOptional
            // registration. Limit external mods to known releases with no shared simulation.
            bool knownOptional =
                string.Equals(entry.Guid, ModCapabilityMap.HelmVrGuid, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(entry.Guid, "com.DogEggz.sailwind.freecameraandcollision", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(entry.Guid, "DogEggz.Moorlinefix", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(entry.Guid, "com.nandbrew.nandcommand", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(entry.Guid, "com.nandbrew.bettertables", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(entry.Guid, "com.skeptic043.sailwind.voyagerecorder", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(entry.Guid, "com.skeptic043.sailwind.newbeginnings", StringComparison.OrdinalIgnoreCase) ||
                (string.Equals(entry.Guid, "com.pander33.sailwind.heraldchat", StringComparison.OrdinalIgnoreCase) &&
                 string.Equals(entry.Version, "0.1.0", StringComparison.Ordinal)) ||
                (string.Equals(entry.Guid, "com.pander33.sailwind.newyearfireworks", StringComparison.OrdinalIgnoreCase) &&
                 string.Equals(entry.Version, "1.0.0", StringComparison.Ordinal));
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
                if (!string.Equals(p.Version ?? "", c.Version ?? "", StringComparison.OrdinalIgnoreCase))
                {
                    detail = $"Pinned mod version mismatch for {p.Guid}: server requires {p.Version}, client has {c.Version}.";
                    return false;
                }
                // Keep all authority recorded in the pin. New opt-in capability bits
                // for this exact EO release are intersected with the pin on admission.
                bool isEconomyOverhaul = string.Equals(p.Guid, CargoPriceGridProvider.EconomyOverhaulGuid,
                    StringComparison.OrdinalIgnoreCase);
                ulong allowedExtras = 0;
                if (isEconomyOverhaul && p.Version == CargoPriceGridProvider.EconomyOverhaulVersion)
                    allowedExtras |= (ulong)(ModFeatures.DedicatedFinancedCargo124 | ModFeatures.AtomicCargoCredit124);
                if (isEconomyOverhaul && (p.Version == "1.2.4" || p.Version == "1.2.4.0"))
                    allowedExtras |= (ulong)(ModFeatures.EconomyCargoCondition124 | ModFeatures.EconomyOfficeActions124);
                if (isEconomyOverhaul && p.Version == CargoPriceGridProvider.EconomyOverhaulVersion)
                    allowedExtras |= (ulong)(ModFeatures.EconomyNativeQuotes124 | ModFeatures.EoMarketContinuation124 | ModFeatures.EconomyNativeCredit124);
                // Negotiate these adapters per peer. Visuals are cosmetic; the wage
                // receipt is a private optional route, not a requirement for older pins.
                ulong optionalFeatures = isEconomyOverhaul ? (ulong)(ModFeatures.EoTraderVisual124 | ModFeatures.EoTraderFleet124) : 0;
                if (isEconomyOverhaul && p.Version == CargoPriceGridProvider.EconomyOverhaulVersion)
                    optionalFeatures |= (ulong)ModFeatures.EconomyCreditPayoff124;
                if (isEconomyOverhaul && (p.Version == "1.2.4" || p.Version == "1.2.4.0"))
                    optionalFeatures |= (ulong)OfficeWagesReceipt.Feature;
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
                if (c.FeatureFlags != 0UL || WorldCriticalGuids.Contains(c.Guid))
                {
                    detail = $"Extra incompatible mod not enabled on server: {c.Guid} ({c.Version}).";
                    return false;
                }
            }

            detail = "";
            return true;
        }

        // SMC3 snapshot shared by checkpoint persistence and the explicit startup migration.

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


        private static bool NormalizeCapabilities(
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

        private static void ParseRequiredSpec(string spec, out string guid, out string version)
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
