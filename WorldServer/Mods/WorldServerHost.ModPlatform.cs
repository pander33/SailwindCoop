using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using LiteNetLib;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        private void HandleModStateWrite(WorldClientSession session, ModStateWriteMsg msg, long logicNowMs, long wallNowMs, int payloadBytes)
        {
            if (ModApi == null || ModRouter == null || session == null || msg == null)
                return;

            if (!ModRouter.TryConsumeStateWriteQuota(session.SessionId, logicNowMs, payloadBytes))
            {
                if (msg.ClientRequestGuid != Guid.Empty)
                {
                    bool isStatusQuery = msg.WriteMode == ModStateWriteMode.DurableWalTransaction &&
                        (msg.Ops == null || msg.Ops.Length == 0);
                    _transport.SendToPeer(session.SessionId, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered, new OperationReceiptMsg
                    {
                        OperationId = 0UL,
                        ClientRequestGuid = msg.ClientRequestGuid,
                        Status = (byte)(isStatusQuery ? OperationReceiptStatus.UnknownOrArchived : OperationReceiptStatus.Rejected),
                        DomainRevision = Database.DomainRevision,
                        ResultPayload = Encoding.UTF8.GetBytes("ModStateWrite rate limit exceeded."),
                    });
                }
                return;
            }

            Clusterer.CurrentBubbles.TryGetValue(session.Routing.BubbleId, out ActiveBubble bubble);
            bool ok = ModApi.ApplyClientWrite(
                session.PlayerId,
                session.NetId,
                bubble,
                session.Routing.IsBubbleLeader,
                session.Routing.BubbleEpoch,
                null,
                session.ModApis,
                msg,
                wallNowMs,
                out OperationReceiptMsg receipt,
                out List<ModStateDeltaEntry> emittedDeltas);

            if (receipt != null)
                _transport.SendToPeer(session.SessionId, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered, receipt);

            if (ok && emittedDeltas != null && emittedDeltas.Count > 0)
                BroadcastModDeltas(session.NetId, emittedDeltas);
        }

        private void BroadcastServerPluginDelta(ModStateDeltaEntry entry)
        {
            if (entry == null) return;
            BroadcastModDeltas(1u, new List<ModStateDeltaEntry>(1) { entry });
        }

        private void BroadcastModDeltas(uint sourceNetId, List<ModStateDeltaEntry> entries)
        {
            if (entries == null || entries.Count == 0) return;
            foreach (WorldClientSession target in _sessionsById.Values)
            {
                if ((target.Stage != PeerJoinStage.Playing &&
                     !(target.Stage == PeerJoinStage.WaitingCatchUpAck && target.InitialModBaselinesSent)) ||
                    target.NetId == 0u)
                    continue;

                var byMod = new Dictionary<uint, List<ModStateDeltaEntry>>();
                for (int i = 0; i < entries.Count; i++)
                {
                    ModStateDeltaEntry e = entries[i];
                    if (e == null || e.ModId == SystemServerEndpointsModId && e.KeyId == MissionPortPolicy.SystemKey &&
                        !target.SupportsMissionPortPolicy) continue;
                    if (e.ModId != ModStateStore.SystemPeerDirectoryModId &&
                        e.ModId != SystemServerEndpointsModId &&
                        !HasModId(target.ModApis, e.ModId))
                        continue;

                    if (e.Visibility == ModVisibility.OwnerOnly)
                    {
                        if (e.Scope != ModStateScope.Player || e.EntityGuid != target.PlayerId)
                            continue;
                    }
                    else if (e.Visibility == ModVisibility.BubbleOnly)
                    {
                        bool serverSystemDelete = sourceNetId == 1u && (e.DeltaFlags & ModStateDeltaFlags.Deleted) != 0;
                        if (!serverSystemDelete && !CanReceiveBubbleOnlyDelta(target, e, sourceNetId))
                            continue;
                    }

                    if (!byMod.TryGetValue(e.ModId, out List<ModStateDeltaEntry> modList))
                        byMod[e.ModId] = modList = new List<ModStateDeltaEntry>();
                    modList.Add(ModScopeWire.ForClient(e, target.ModApis));
                }

                foreach (var kv in byMod)
                {
                    int idx = 0;
                    while (idx < kv.Value.Count)
                    {
                        var batch = new List<ModStateDeltaEntry>(ModStateDeltaMsg.MaxEntries);
                        int est = 12;
                        while (idx < kv.Value.Count && batch.Count < ModStateDeltaMsg.MaxEntries)
                        {
                            int eb = kv.Value[idx].EstimateWireBytes();
                            if (batch.Count > 0 && est + eb > ModStateDeltaMsg.MaxTotalBytes - 128)
                                break;
                            batch.Add(kv.Value[idx++]);
                            est += eb;
                        }
                        byte deltaChannel = target.Stage == PeerJoinStage.WaitingCatchUpAck || kv.Key == SystemServerEndpointsModId
                            ? PeerExt.InteractiveChannel
                            : PeerExt.BulkStateChannel;
                        _transport.SendToPeer(target.SessionId, deltaChannel, DeliveryMethod.ReliableOrdered, new ModStateDeltaMsg
                        {
                            ModId = kv.Key,
                            SourceNetId = sourceNetId,
                            Entries = batch.ToArray(),
                        });
                    }
                }
            }
        }

        private bool CanReceiveBubbleOnlyDelta(WorldClientSession target, ModStateDeltaEntry e, uint sourceNetId)
        {
            if (target == null || target.Routing.BubbleId == 0u ||
                !Clusterer.CurrentBubbles.TryGetValue(target.Routing.BubbleId, out ActiveBubble tb))
                return false;

            switch (e.Scope)
            {
                case ModStateScope.Vessel:
                {
                    ushort boatIdx = (ushort)Math.Min(ushort.MaxValue, e.EntityUInt);
                    if (boatIdx == 0 && e.EntityGuid != Guid.Empty && Database.Vessels.TryGetValue(e.EntityGuid, out VesselRecord vr))
                        boatIdx = vr.BoatIndex;
                    return boatIdx != 0 && tb.SimulatedBoatIndices.Contains(boatIdx);
                }

                case ModStateScope.Item:
                {
                    if (ModApi != null && ModApi.TryResolveItemContext(e.EntityUInt, out _, out ushort boatIdx, out Guid holderId))
                    {
                        if (boatIdx != 0)
                            return tb.SimulatedBoatIndices.Contains(boatIdx);
                        if (holderId != Guid.Empty && _onlineSessionByPlayerId.TryGetValue(holderId, out uint hSid) &&
                            _sessionsById.TryGetValue(hSid, out WorldClientSession holderSess))
                            return holderSess.Routing.BubbleId == tb.BubbleId;
                    }
                    return sourceNetId != 0u &&
                           _sessionsByNetId.TryGetValue(sourceNetId, out WorldClientSession srcItemSess) &&
                           srcItemSess.Routing.BubbleId == tb.BubbleId;
                }

                case ModStateScope.Player:
                {
                    if (e.EntityGuid == Guid.Empty) return false;
                    if (_onlineSessionByPlayerId.TryGetValue(e.EntityGuid, out uint pSid) &&
                        _sessionsById.TryGetValue(pSid, out WorldClientSession subjectSess))
                        return subjectSess.Routing.BubbleId == tb.BubbleId;
                    return Database.Players.TryGetValue(e.EntityGuid, out PlayerRecord spr) &&
                           spr.CurrentBubbleId == tb.BubbleId;
                }

                default:
                    return sourceNetId != 0u &&
                           _sessionsByNetId.TryGetValue(sourceNetId, out WorldClientSession srcSess) &&
                           srcSess.Routing.BubbleId == tb.BubbleId;
            }
        }

        private void SendModBaselines(WorldClientSession target, List<ModStateBaselineMsg> baselines, byte channel = PeerExt.BulkStateChannel)
        {
            if (target == null || baselines == null || baselines.Count == 0) return;
            for (int i = 0; i < baselines.Count; i++)
            {
                ModStateDeltaEntry[] entries = baselines[i].Entries;
                for (int n = 0; n < (entries?.Length ?? 0); n++) entries[n] = ModScopeWire.ForClient(entries[n], target.ModApis);
                _transport.SendToPeer(target.SessionId, channel, DeliveryMethod.ReliableOrdered, baselines[i]);
            }
        }

        internal const ushort SystemBerthKeyId = 2;

        // A complete, ordered replacement. Index zero starts a new list, including on removal.
        private void AppendCustomBerths(List<ModStateDeltaEntry> entries, bool sendEmpty)
        {
            uint index = 0;
            foreach (var spec in Ports.ExtraBerths)
            {
                entries.Add(new ModStateDeltaEntry
                {
                    ModId = SystemServerEndpointsModId, KeyId = SystemBerthKeyId,
                    Scope = ModStateScope.Global, Visibility = ModVisibility.Public,
                    WritePolicy = ModWritePolicy.ServerPluginOnly, DeltaFlags = ModStateDeltaFlags.FromServerPlugin,
                    EntityUInt = index++, Value = spec.EncodeDock(),
                });
            }
            if (index == 0 && sendEmpty)
                entries.Add(new ModStateDeltaEntry
                {
                    ModId = SystemServerEndpointsModId, KeyId = SystemBerthKeyId,
                    Scope = ModStateScope.Global, Visibility = ModVisibility.Public,
                    WritePolicy = ModWritePolicy.ServerPluginOnly,
                    DeltaFlags = ModStateDeltaFlags.FromServerPlugin | ModStateDeltaFlags.Deleted,
                });
        }

        private ModStateDeltaEntry BuildMissionPortPolicyDelta() => new ModStateDeltaEntry
        {
            ModId = SystemServerEndpointsModId, KeyId = MissionPortPolicy.SystemKey,
            Scope = ModStateScope.Global, Visibility = ModVisibility.Public,
            WritePolicy = ModWritePolicy.ServerPluginOnly, DeltaFlags = ModStateDeltaFlags.FromServerPlugin,
            Value = MissionPortPolicy.Encode(PreparedMissionPorts.BuildAllowedMask(Ports)),
        };

        private void SendMissionPortPolicyAtJoin(WorldClientSession session)
        {
            if (!session.SupportsMissionPortPolicy) return;
            _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered,
                new ModStateDeltaMsg
                {
                    ModId = SystemServerEndpointsModId, SourceNetId = 1u,
                    Entries = new[] { BuildMissionPortPolicyDelta() },
                });
        }

        private void BroadcastCustomBerths()
        {
            if (_sessionsById.Count == 0) return;
            var entries = new List<ModStateDeltaEntry>();
            AppendCustomBerths(entries, sendEmpty: true);
            entries.Add(BuildMissionPortPolicyDelta());
            BroadcastModDeltas(1u, entries);
        }

        private List<ModStateDeltaEntry> BuildSystemPeerDirectoryEntries(uint excludeNetId)
        {
            var list = new List<ModStateDeltaEntry>();
            foreach (WorldClientSession s in _sessionsById.Values)
            {
                if (s.Stage != PeerJoinStage.Playing || s.NetId == 0u || s.NetId == excludeNetId || s.PlayerId == Guid.Empty)
                    continue;
                list.Add(BuildPeerDirectoryDeltaEntry(s.NetId, s.PlayerId, s.PlayerName, s.ModApis, deleted: false));
            }
            AppendCustomBerths(list, sendEmpty: false);
            if (ModApi != null && ModApi.TryGetGlobal(SystemServerEndpointsModId, SystemServerEndpointsKeyId, out byte[] epBytes, out uint epRev))
            {
                list.Add(new ModStateDeltaEntry
                {
                    ModId = SystemServerEndpointsModId,
                    Scope = ModStateScope.Global,
                    Visibility = ModVisibility.Public,
                    WritePolicy = ModWritePolicy.ServerPluginOnly,
                    DeltaFlags = ModStateDeltaFlags.FromServerPlugin,
                    KeyId = SystemServerEndpointsKeyId,
                    Revision = epRev,
                    Value = epBytes ?? Array.Empty<byte>(),
                });
            }
            return list;
        }

        private void BroadcastPeerDirectoryDelta(uint peerNetId, Guid playerId, string playerName, ModRegistrationRecord[] mods, bool deleted)
        {
            if (peerNetId == 0u || playerId == Guid.Empty) return;
            ModStateDeltaEntry entry = BuildPeerDirectoryDeltaEntry(peerNetId, playerId, playerName, mods, deleted);
            var delta = new ModStateDeltaMsg
            {
                ModId = ModStateStore.SystemPeerDirectoryModId,
                SourceNetId = 1u,
                Entries = new[] { entry },
            };
            foreach (WorldClientSession other in _sessionsById.Values)
            {
                if (other.NetId == peerNetId) continue;
                bool waitingAfterInitial = other.Stage == PeerJoinStage.WaitingCatchUpAck && other.InitialModBaselinesSent;
                if (other.Stage != PeerJoinStage.Playing && !waitingAfterInitial) continue;
                byte channel = waitingAfterInitial ? PeerExt.InteractiveChannel : PeerExt.BulkStateChannel;
                _transport.SendToPeer(other.SessionId, channel, DeliveryMethod.ReliableOrdered, delta);
            }
        }

        private static ModStateDeltaEntry BuildPeerDirectoryDeltaEntry(uint peerNetId, Guid playerId, string playerName, ModRegistrationRecord[] mods, bool deleted)
        {
            byte[] payload = Array.Empty<byte>();
            if (!deleted)
            {
                ModRegistrationRecord[] arr = mods ?? Array.Empty<ModRegistrationRecord>();
                int count = Math.Min(HelloExtMsg.MaxClientModApis, arr.Length);
                string cleanName = string.IsNullOrEmpty(playerName) ? "" : (playerName.Length > 64 ? playerName.Substring(0, 64) : playerName);
                using (var ms = new MemoryStream(2 + count * 6 + 68))
                using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
                {
                    bw.Write((ushort)count);
                    for (int i = 0; i < count; i++)
                    {
                        ModRegistrationRecord m = arr[i];
                        bw.Write(m != null ? m.ModId : 0u);
                        bw.Write(m != null ? m.SchemaVersion : (ushort)0);
                    }
                    bw.Write(cleanName);
                    payload = ms.ToArray();
                }
            }

            return new ModStateDeltaEntry
            {
                ModId = ModStateStore.SystemPeerDirectoryModId,
                Scope = ModStateScope.Player,
                DeltaFlags = deleted ? ModStateDeltaFlags.Deleted : ModStateDeltaFlags.FromServerPlugin,
                Visibility = ModVisibility.Public,
                WritePolicy = ModWritePolicy.ServerPluginOnly,
                KeyId = 1,
                EntityGuid = playerId,
                EntityUInt = peerNetId,
                EntitySceneKey = "",
                Revision = deleted ? 2u : 1u,
                Value = payload,
            };
        }

        private void SendModWorldStatuses(WorldClientSession session, HelloExtMsg hello)
        {
            if (ModCompat == null) return;
            ModRegistrationRecord[] registrations = SanitizeSessionModApis(hello.ClientModApis);
            foreach (ModRegistrationRecord row in registrations)
            {
                string note = ModWorldPolicy.IsInactive(session.EffectiveModApis, row.ModId)
                    ? ModCompat.DescribeNewInactive(row, session.Capabilities) : null;
                if (note != null) EmitLog("[Mods] " + SanitizeForLog(note, 320));
            }
            var rows = ModCompat.BuildWorldStatuses(session.Capabilities, registrations, session.EffectiveModApis, Config);
            if (rows.Count > 0)
                _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered,
                    ModScopeWire.WriteStatusList(rows));
        }

        private bool SharedCatalogRequires(string guid)
        {
            if (!Config.AutoRequireSharedClientMods || ModSharing == null ||
                ServerModCompatCoordinator.IsNonRequirableClientExcludedGuid(guid)) return false;
            foreach (var entry in ModSharing.GetSnapshot(CurrentLogicMs())?.Entries ?? Array.Empty<ModEntry>())
                if (entry?.Plugins != null && Array.Exists(entry.Plugins,
                    p => string.Equals(p?.Guid?.Trim(), guid, StringComparison.OrdinalIgnoreCase))) return true;
            return false;
        }

        private static ModRegistrationRecord[] SanitizeSessionModApis(ModRegistrationRecord[] raw)
        {
            if (raw == null || raw.Length == 0) return Array.Empty<ModRegistrationRecord>();
            int count = Math.Min(HelloExtMsg.MaxClientModApis, raw.Length);
            var list = new List<ModRegistrationRecord>(count);
            for (int i = 0; i < count; i++)
            {
                ModRegistrationRecord r = raw[i];
                if (r == null || string.IsNullOrWhiteSpace(r.ModGuid)) continue;
                string guid = ModIdHasher.NormalizeGuid(r.ModGuid);
                if (!ModIdHasher.IsValidModGuid(guid, allowReservedCoopPrefix: false)) continue;
                list.Add(new ModRegistrationRecord
                {
                    ModGuid = guid,
                    DisplayName = ModIdHasher.SanitizeToken(r.DisplayName, ModIdHasher.MaxDisplayNameChars),
                    ModVersion = ModIdHasher.SanitizeToken(r.ModVersion, ModIdHasher.MaxModVersionChars),
                    ModId = ModIdHasher.ComputeModId(guid),
                    SchemaVersion = r.SchemaVersion == 0 ? (ushort)1 : r.SchemaVersion,
                    Requirement = r.Requirement,
                    ConfigFingerprint = r.ConfigFingerprint,
                    PrefabFingerprint = r.PrefabFingerprint,
                    Flags = r.Flags,
                });
            }
            return list.ToArray();
        }

        private static bool HasModId(ModRegistrationRecord[] mods, uint modId)
        {
            if (mods == null || modId == 0u) return false;
            for (int i = 0; i < mods.Length; i++)
                if (mods[i] != null && mods[i].ModId == modId) return true;
            return false;
        }

        private PeerSessionSnapshot BuildPeerSnapshot(WorldClientSession s)
        {
            ushort aboardBoat = (s.AboardBoatIndex != 0 && s.AboardBoatIndex != ushort.MaxValue) ? s.AboardBoatIndex : (ushort)0;
            Vector3 pos = s.Routing.RealPos;
            if (pos == Vector3.zero &&
                aboardBoat != 0 &&
                Database.TryGetVesselByBoatIndex(aboardBoat, out VesselRecord aboardVessel) &&
                aboardVessel != null)
            {
                pos = aboardVessel.RealPos;
            }
            return new PeerSessionSnapshot
            {
                SessionId = s.SessionId,
                NetId = s.NetId,
                PlayerId = s.PlayerId,
                PlayerName = s.PlayerName,
                BubbleId = s.Routing.BubbleId,
                IsBubbleLeader = s.Routing.IsBubbleLeader,
                AboardBoatIndex = aboardBoat,
                PingMs = s.PingMs,
                RealX = pos.x,
                RealY = pos.y,
                RealZ = pos.z,
            };
        }

        private static bool IsWindowsReservedDeviceName(string stem)
        {
            if (string.IsNullOrEmpty(stem)) return false;
            switch (stem.ToLowerInvariant())
            {
                case "con":
                case "prn":
                case "aux":
                case "nul":
                case "com1":
                case "com2":
                case "com3":
                case "com4":
                case "com5":
                case "com6":
                case "com7":
                case "com8":
                case "com9":
                case "lpt1":
                case "lpt2":
                case "lpt3":
                case "lpt4":
                case "lpt5":
                case "lpt6":
                case "lpt7":
                case "lpt8":
                case "lpt9":
                    return true;
                default:
                    return false;
            }
        }

        private static string SanitizePluginFolderName(string pluginGuid)
        {
            string normalized = ModIdHasher.NormalizeGuid(pluginGuid).ToLowerInvariant();
            if (string.IsNullOrEmpty(normalized))
                throw new InvalidOperationException("Plugin GUID must not be empty.");
            var sb = new StringBuilder(normalized.Length);
            for (int i = 0; i < normalized.Length; i++)
            {
                char c = normalized[i];
                if ((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '.' || c == '-' || c == '_')
                    sb.Append(c);
                else
                    sb.Append('_');
            }
            string safe = sb.ToString().Trim('.');
            if (string.IsNullOrEmpty(safe) || safe == "." || safe == "..")
                throw new InvalidOperationException("Plugin GUID cannot map to a safe directory name.");
            int dot = safe.IndexOf('.');
            string stem = dot >= 0 ? safe.Substring(0, dot) : safe;
            if (IsWindowsReservedDeviceName(stem))
                safe = "_" + safe;
            return safe;
        }

        private static string TrimNonRootSep(string fullPath)
        {
            string root = Path.GetPathRoot(fullPath) ?? "";
            return fullPath.Length > root.Length
                ? fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                : fullPath;
        }

        private static bool HasReparsePointInPath(string rootDir, string targetDir)
        {
            StringComparison pathCmp = Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            string rootTrimmed = TrimNonRootSep(Path.GetFullPath(rootDir));
            string walk = TrimNonRootSep(Path.GetFullPath(targetDir));
            while (!string.IsNullOrEmpty(walk))
            {
#if HEADLESS_SERVER
                if (new DirectoryInfo(walk).LinkTarget != null || new FileInfo(walk).LinkTarget != null)
                    return true;
#endif
                try
                {
                    if ((File.GetAttributes(walk) & FileAttributes.ReparsePoint) != 0)
                        return true;
                }
                catch (FileNotFoundException) { }
                catch (DirectoryNotFoundException) { }

                if (string.Equals(walk, rootTrimmed, pathCmp))
                    break;
                DirectoryInfo parent = Directory.GetParent(walk);
                if (parent == null) break;
                walk = TrimNonRootSep(parent.FullName);
            }
            return false;
        }

        private sealed class ScopedServerWorldView : ISailwindServerWorldView
        {
            private readonly WorldServerHost _host;
            private readonly string _immutablePluginGuid;
            private readonly object _fallbackSync = new object();

            private object DataLock => _host.WalTx != null ? _host.WalTx.SyncRoot : (_host.Economy != null ? _host.Economy.TxSyncRoot : _fallbackSync);

            public ScopedServerWorldView(WorldServerHost host, string immutablePluginGuid)
            {
                _host = host;
                _immutablePluginGuid = immutablePluginGuid ?? "";
            }

            public bool IsPaused => _host.WalTx.CaptureCommitted(_ => _host._paused);
            public int StartRegion => _host.WalTx.CaptureCommitted(db => db.StartRegion);
            public bool IsSingleCrewMode => _host.WalTx.CaptureCommitted(_ => _host.Economy != null && _host.Economy.IsSingleCrewMode);

            public ulong EconomyRevision => _host.WalTx.CaptureCommitted(db => unchecked((ulong)db.DomainRevision +
                (_host.ModCompat != null ? _host.ModCompat.CompatEconomyRevision : 0UL)));

            public string GetPluginDataDirectory()
            {
                StringComparison pathCmp = Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                string safeFolder = SanitizePluginFolderName(_immutablePluginGuid);
                string worldRoot = TrimNonRootSep(Path.GetFullPath(_host._worldDir));
                string pluginDataRoot = TrimNonRootSep(Path.GetFullPath(Path.Combine(worldRoot, "plugin_data")));
                string resolved = Path.GetFullPath(Path.Combine(pluginDataRoot, safeFolder));
                string expectedPrefix = pluginDataRoot.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal)
                    ? pluginDataRoot
                    : (pluginDataRoot + Path.DirectorySeparatorChar);
                if (!resolved.StartsWith(expectedPrefix, pathCmp))
                    throw new InvalidOperationException("Plugin data directory escaped world directory.");
                if (HasReparsePointInPath(worldRoot, resolved))
                    throw new InvalidOperationException("Symlink/reparse segment rejected inside plugin data directory.");
                Directory.CreateDirectory(resolved);
                return resolved;
            }

            public IReadOnlyList<VesselWorldSnapshot> GetVessels()
            {
                lock (DataLock)
                {
                _host.WalTx?.EnsureCommittedCutLocked();
                var vessels = new List<VesselRecord>(_host.Database.Vessels.Values);
                vessels.Sort((a, b) => a.BoatIndex.CompareTo(b.BoatIndex));
                var result = new List<VesselWorldSnapshot>(vessels.Count);
                for (int i = 0; i < vessels.Count; i++)
                {
                    VesselRecord v = vessels[i];
                    if (v == null || v.IsStored) continue;
                    int mooredCount = 0;
                    if (v.Moorings != null)
                    {
                        for (int m = 0; m < v.Moorings.Count; m++)
                            if (v.Moorings[m].IsActive) mooredCount++;
                    }
                    Quaternion q = v.Rot;
                    double qLenSq = (double)q.x * q.x + (double)q.y * q.y + (double)q.z * q.z + (double)q.w * q.w;
                    float yawDeg = 0f;
                    if (qLenSq > 1e-10)
                    {
                        double invLen = 1.0 / Math.Sqrt(qLenSq);
                        double qx = q.x * invLen, qy = q.y * invLen, qz = q.z * invLen, qw = q.w * invLen;
                        double siny = 2.0 * (qw * qy + qx * qz);
                        double cosy = 1.0 - 2.0 * (qx * qx + qy * qy);
                        yawDeg = (float)(Math.Atan2(siny, cosy) * (180.0 / Math.PI));
                        if (float.IsNaN(yawDeg) || float.IsInfinity(yawDeg)) yawDeg = 0f;
                        else
                        {
                            if (yawDeg < 0f) yawDeg += 360f;
                            if (yawDeg >= 360f) yawDeg -= 360f;
                        }
                    }

                    float speedMps = 0f;
                    if (v.SimState == VesselSimState.Simulated)
                    {
                        speedMps = (float)Math.Sqrt((double)v.LinearVel.x * v.LinearVel.x + (double)v.LinearVel.z * v.LinearVel.z);
                        if (float.IsNaN(speedMps) || float.IsInfinity(speedMps)) speedMps = 0f;
                    }

                    string vOwnerCrewName = "";
                    if (v.OwnerCrewId != Guid.Empty && _host.Database.Crews.TryGetValue(v.OwnerCrewId, out CrewRecord vCrew) && vCrew != null)
                        vOwnerCrewName = SanitizeForLog(vCrew.Name);

                    result.Add(new VesselWorldSnapshot
                    {
                        VesselId = v.VesselId,
                        BoatIndex = v.BoatIndex,
                        PrefabIndex = v.PrefabIndex,
                        HullName = DescribeBoatSceneIndex(v.PrefabIndex),
                        CustomName = SanitizeForLog(v.CustomName ?? "", VesselManifestDto.MaxCustomNameChars),
                        OwnerCrewId = v.OwnerCrewId,
                        OwnerCrewName = vOwnerCrewName,
                        SimState = v.SimState,
                        BubbleId = v.AssignedBubbleId,
                        X = v.RealPos.x,
                        Y = v.RealPos.y,
                        Z = v.RealPos.z,
                        HeadingDeg = yawDeg,
                        SpeedMps = speedMps,
                        AnchorSet = v.AnchorSet,
                        MooredCount = mooredCount,
                        HullDamage = v.HullDamage,
                        WaterLevel = v.WaterLevel,
                        Oakum = v.Oakum,
                    });
                }
                return result;
                }
            }

            public IReadOnlyList<PlayerWorldSnapshot> GetPlayers(bool includeOffline = true)
            {
                lock (DataLock)
                {
                _host.WalTx?.EnsureCommittedCutLocked();
                var result = new List<PlayerWorldSnapshot>(_host.Database.Players.Count + 4);
                var seen = new HashSet<Guid>();
                foreach (PlayerRecord pr in _host.Database.Players.Values)
                {
                    if (pr == null || pr.PlayerId == Guid.Empty) continue;
                    seen.Add(pr.PlayerId);

                    WorldClientSession sess = null;
                    if (_host._onlineSessionByPlayerId.TryGetValue(pr.PlayerId, out uint sid))
                        _host._sessionsById.TryGetValue(sid, out sess);

                    bool isOnline = sess != null && sess.Stage == PeerJoinStage.Playing;
                    if (!includeOffline && !isOnline) continue;

                    Vector3 pos = pr.SupportPos;
                    ushort aboardBoat = 0;
                    string supportSceneKey = pr.SupportSceneKey ?? "";
                    if (isOnline)
                    {
                        aboardBoat = (sess.AboardBoatIndex != 0 && sess.AboardBoatIndex != ushort.MaxValue) ? sess.AboardBoatIndex : (ushort)0;
                        pos = sess.Routing.RealPos;
                        if (aboardBoat != 0 &&
                            _host.Database.TryGetVesselByBoatIndex(aboardBoat, out VesselRecord av) && av != null)
                        {
                            if (pos == Vector3.zero)
                                pos = av.RealPos;
                        }
                    }
                    else if (pr.SupportKind == SupportAnchorKind.Vessel)
                    {
                        VesselRecord ov = null;
                        if (pr.SupportVesselId != Guid.Empty)
                            _host.Database.Vessels.TryGetValue(pr.SupportVesselId, out ov);
                        if (ov == null && pr.SupportBoatIndex != 0 && pr.SupportBoatIndex != ushort.MaxValue)
                            _host.Database.TryGetVesselByBoatIndex(pr.SupportBoatIndex, out ov);
                        if (ov != null && !ov.IsStored)
                        {
                            aboardBoat = ov.BoatIndex;
                            pos = ov.RealPos + (ov.Rot * pr.SupportPos);
                        }
                        else
                        {
                            aboardBoat = 0;
                            supportSceneKey = "";
                            pos = _host.Database.DefaultSpawnPos;
                        }
                    }

                    int[] activeWallet = _host.Economy != null
                        ? (_host.Economy.ResolveActiveWallet(pr, out _) ?? pr.Currencies ?? new int[4])
                        : (pr.Currencies ?? new int[4]);
                    int[] curCopy = new int[4];
                    Array.Copy(activeWallet, curCopy, Math.Min(4, activeWallet.Length));

                    string pCrewName = "";
                    if (pr.CrewId != Guid.Empty && _host.Database.Crews.TryGetValue(pr.CrewId, out CrewRecord pCrew) && pCrew != null)
                        pCrewName = SanitizeForLog(pCrew.Name);

                    result.Add(new PlayerWorldSnapshot
                    {
                        PlayerId = pr.PlayerId,
                        Name = SanitizeForLog(pr.Name),
                        IsOnline = isOnline,
                        NetId = isOnline ? sess.NetId : 0u,
                        BubbleId = isOnline ? sess.Routing.BubbleId : 0u,
                        IsBubbleLeader = isOnline && sess.Routing.IsBubbleLeader,
                        CrewId = pr.CrewId,
                        CrewName = pCrewName,
                        AboardBoatIndex = aboardBoat,
                        SupportKind = aboardBoat != 0 ? SupportAnchorKind.Vessel : SupportAnchorKind.Shore,
                        SupportSceneKey = supportSceneKey,
                        X = pos.x,
                        Y = pos.y,
                        Z = pos.z,
                        Currencies = curCopy,
                        IsSleeping = pr.IsSleeping,
                        LastSeenUtcMs = pr.LastSeenUtcMs,
                    });
                }

                foreach (WorldClientSession sess in _host._sessionsById.Values)
                {
                    if (sess.Stage != PeerJoinStage.Playing || sess.PlayerId == Guid.Empty || !seen.Add(sess.PlayerId))
                        continue;
                    ushort aboardBoat = (sess.AboardBoatIndex != 0 && sess.AboardBoatIndex != ushort.MaxValue) ? sess.AboardBoatIndex : (ushort)0;
                    Vector3 pos = sess.Routing.RealPos;
                    if (pos == Vector3.zero && aboardBoat != 0 &&
                        _host.Database.TryGetVesselByBoatIndex(aboardBoat, out VesselRecord av) && av != null)
                    {
                        pos = av.RealPos;
                    }
                    result.Add(new PlayerWorldSnapshot
                    {
                        PlayerId = sess.PlayerId,
                        Name = SanitizeForLog(sess.PlayerName),
                        IsOnline = true,
                        NetId = sess.NetId,
                        BubbleId = sess.Routing.BubbleId,
                        IsBubbleLeader = sess.Routing.IsBubbleLeader,
                        AboardBoatIndex = aboardBoat,
                        SupportKind = aboardBoat != 0 ? SupportAnchorKind.Vessel : SupportAnchorKind.Shore,
                        X = pos.x,
                        Y = pos.y,
                        Z = pos.z,
                    });
                }

                return result;
                }
            }

            public IReadOnlyList<BubbleWorldSnapshot> GetActiveBubbles() => _host.WalTx.CaptureCommitted(_ => CaptureActiveBubbles());

            private IReadOnlyList<BubbleWorldSnapshot> CaptureActiveBubbles()
            {
                if (_host._finalDrainPhase != FinalDrainPhase.NotStarted || _host._sessionsById.Count == 0)
                    return Array.Empty<BubbleWorldSnapshot>();
                long nowLogicMs = _host.CurrentLogicMs();
                var list = new List<BubbleWorldSnapshot>(_host.Clusterer.CurrentBubbles.Count);
                foreach (ActiveBubble b in _host.Clusterer.CurrentBubbles.Values)
                {
                    if (b == null) continue;
                    BubbleWaveState ws = null;
                    _host._bubbleWaveStateByBubbleId.TryGetValue(b.BubbleId, out ws);
                    bool hasWind = ws != null &&
                                   ws.HasWind &&
                                   ws.ProducerNetId == b.LeaderNetId &&
                                   (nowLogicMs - ws.LastWindLogicMs) >= 0L &&
                                   (nowLogicMs - ws.LastWindLogicMs) <= LiveWindTtlMs;
                    list.Add(new BubbleWorldSnapshot
                    {
                        BubbleId = b.BubbleId,
                        BubbleEpoch = b.BubbleEpoch,
                        LeaderNetId = b.LeaderNetId,
                        CentroidX = b.Centroid.x,
                        CentroidZ = b.Centroid.z,
                        MemberNetIds = b.MemberNetIds != null ? b.MemberNetIds.ToArray() : Array.Empty<uint>(),
                        SimulatedBoatIndices = b.SimulatedBoatIndices != null ? b.SimulatedBoatIndices.ToArray() : Array.Empty<ushort>(),
                        HasWind = hasWind,
                        WindX = hasWind ? ws.LiveWind.x : 0f,
                        WindZ = hasWind ? ws.LiveWind.z : 0f,
                    });
                }
                return list;
            }

            private static bool IsUnmutatedSyntheticStarterMarket(PortMarketRecord p)
            {
                if (p == null || p.PortId < 1 || p.PortId > 3 || p.PortRevision != 1u)
                    return false;
                if (p.Goods == null || p.Goods.Count != 3)
                    return false;
                return p.Goods[0].GoodId == 10 && Math.Abs(p.Goods[0].Supply - 40f) < 0.01f && Math.Abs(p.Goods[0].CurrentPrice - 20f) < 0.01f &&
                       p.Goods[1].GoodId == 11 && Math.Abs(p.Goods[1].Supply - 25f) < 0.01f && Math.Abs(p.Goods[1].CurrentPrice - 45f) < 0.01f &&
                       p.Goods[2].GoodId == 12 && Math.Abs(p.Goods[2].Supply - 15f) < 0.01f && Math.Abs(p.Goods[2].CurrentPrice - 80f) < 0.01f;
            }

            public EconomyWorldSnapshot GetEconomySnapshot()
            {
                lock (DataLock)
                {
                _host.WalTx?.EnsureCommittedCutLocked();
                EconomySourceFlags flags = EconomySourceFlags.None;
                int fxDay = 0;
                double[] rates = Array.Empty<double>();
                double[] closes = Array.Empty<double>();
                var portMap = new Dictionary<int, PortMarketWorldSnapshot>();
                DemandEventWorldSnapshot[] demandEvents = Array.Empty<DemandEventWorldSnapshot>();
                RegionalEventWorldSnapshot[] regionalEvents = Array.Empty<RegionalEventWorldSnapshot>();

                if (_host.ModCompat != null)
                {
                    _host.ModCompat.PopulateEconomySnapshot(
                        out flags,
                        out fxDay,
                        out rates,
                        out closes,
                        out List<PortMarketWorldSnapshot> livePorts,
                        out demandEvents,
                        out regionalEvents);
                    for (int i = 0; i < livePorts.Count; i++)
                    {
                        PortMarketWorldSnapshot p = livePorts[i];
                        portMap[p.PortIndex] = p;
                    }
                }

                if (_host.Database.Markets.Count > 0)
                {
                    bool exportedAnyDbPort = false;
                    foreach (PortMarketRecord dbPort in _host.Database.Markets.Values)
                    {
                        if (dbPort == null || IsUnmutatedSyntheticStarterMarket(dbPort)) continue;
                        exportedAnyDbPort = true;
                        var goodsCopy = new MarketGoodsDto[dbPort.Goods != null ? dbPort.Goods.Count : 0];
                        for (int g = 0; g < goodsCopy.Length; g++)
                        {
                            MarketGoodsDto src = dbPort.Goods[g];
                            goodsCopy[g] = new MarketGoodsDto
                            {
                                GoodId = src.GoodId,
                                Supply = src.Supply,
                                BasePrice = src.BasePrice,
                                CurrentPrice = src.CurrentPrice,
                            };
                        }

                        if (portMap.TryGetValue(dbPort.PortId, out PortMarketWorldSnapshot existing))
                        {
                            existing.PortRevision = dbPort.PortRevision;
                            existing.DatabaseGoods = goodsCopy;
                        }
                        else
                        {
                            portMap[dbPort.PortId] = new PortMarketWorldSnapshot
                            {
                                PortIndex = dbPort.PortId,
                                Bonus = float.NaN,
                                Supply = Array.Empty<float>(),
                                PortRevision = dbPort.PortRevision,
                                DatabaseGoods = goodsCopy,
                            };
                        }
                    }
                    if (exportedAnyDbPort)
                        flags |= EconomySourceFlags.DatabaseMarkets;
                }

                if ((rates == null || rates.Length == 0) && _host.Database.CurrencyRates != null && _host.Database.CurrencyRates.Rates != null)
                {
                    rates = (double[])_host.Database.CurrencyRates.Rates.Clone();
                    if (fxDay <= 0) fxDay = _host.Database.CurrencyRates.FxDay;
                }

                var ports = new List<PortMarketWorldSnapshot>(portMap.Values);
                ports.Sort((a, b) => a.PortIndex.CompareTo(b.PortIndex));

                var contracts = new List<ContractWorldSnapshot>();
                foreach (ContractRecord c in _host.Database.Contracts.Values)
                {
                    if (c == null || c.Completed || c.Abandoned) continue;
                    contracts.Add(new ContractWorldSnapshot
                    {
                        ContractId = c.ContractId,
                        OriginPortId = c.OriginPortId,
                        DestinationPortId = c.DestinationPortId,
                        GoodPrefabIndex = c.GoodPrefabIndex,
                        GoodCount = c.GoodCount,
                        DeliveredCount = c.DeliveredCount,
                        TotalPrice = c.TotalPrice,
                        CurrencyIndex = c.CurrencyIndex,
                        DueDay = c.DueDay,
                        CrewId = c.CrewId,
                        Completed = c.Completed,
                        CargoItemIds = (c.CargoItemIds != null && c.CargoItemIds.Count > 0)
                            ? c.CargoItemIds.ToArray()
                            : Array.Empty<uint>(),
                    });
                }

                var crews = new List<CrewWorldSnapshot>(_host.Database.Crews.Count);
                foreach (CrewRecord cr in _host.Database.Crews.Values)
                {
                    if (cr == null) continue;
                    if (cr.SavedMissions != null)
                    {
                        for (int m = 0; m < cr.SavedMissions.Count; m++)
                        {
                            MissionEntry entry = cr.SavedMissions[m];
                            if (entry.GoodPrefabIndex == 0 && entry.GoodCount == 0) continue;
                            byte[] cidBytes = cr.CrewId.ToByteArray();
                            cidBytes[15] ^= (byte)(entry.MissionIndex + 17);
                            contracts.Add(new ContractWorldSnapshot
                            {
                                ContractId = new Guid(cidBytes),
                                OriginPortId = entry.OriginPort,
                                DestinationPortId = entry.DestinationPort,
                                GoodPrefabIndex = entry.GoodPrefabIndex,
                                GoodCount = entry.GoodCount,
                                DeliveredCount = entry.DeliveredGoods,
                                TotalPrice = entry.TotalPrice,
                                CurrencyIndex = 0,
                                DueDay = entry.DueDay,
                                CrewId = cr.CrewId,
                                Completed = false,
                            });
                        }
                    }
                    int[] treasury = new int[4];
                    if (cr.Treasury != null)
                        Array.Copy(cr.Treasury, treasury, Math.Min(4, cr.Treasury.Length));
                    crews.Add(new CrewWorldSnapshot
                    {
                        CrewId = cr.CrewId,
                        Name = SanitizeForLog(cr.Name),
                        UseSharedTreasury = cr.UseSharedTreasury,
                        IsGlobalSingleCrew = cr.IsGlobalSingleCrew,
                        IsExplicitTeam = cr.IsExplicitTeam,
                        Treasury = treasury,
                        MemberCount = cr.MemberPlayerIds != null ? cr.MemberPlayerIds.Count : 0,
                        OwnedVesselIds = cr.OwnedVesselIds != null ? cr.OwnedVesselIds.ToArray() : Array.Empty<Guid>(),
                    });
                }

                return new EconomyWorldSnapshot
                {
                    EconomyRevision = EconomyRevision,
                    Sources = flags,
                    FxDay = fxDay,
                    CurrencyRates = rates ?? Array.Empty<double>(),
                    CurrencyCloses = closes ?? Array.Empty<double>(),
                    Ports = ports.ToArray(),
                    DemandEvents = demandEvents ?? Array.Empty<DemandEventWorldSnapshot>(),
                    RegionalEvents = regionalEvents ?? Array.Empty<RegionalEventWorldSnapshot>(),
                    ActiveContracts = contracts.ToArray(),
                    Crews = crews.ToArray(),
                };
                }
            }

            public IReadOnlyList<ItemWorldSnapshot> GetItems(bool includeTombstones = false)
            {
                lock (DataLock)
                {
                    _host.WalTx?.EnsureCommittedCutLocked();
                    var result = new List<ItemWorldSnapshot>(_host.Database.Items.Count);
                    foreach (ItemRecord ir in _host.Database.Items.Values)
                    {
                        if (ir == null || ir.ItemId == 0u || _host.Database.IsItemAnchoredToStoredVessel(ir)) continue;
                        ItemWorldSnapshot snap = BuildItemSnapshot(ir, out bool effectivelyTombstoned, out _);
                        if (!includeTombstones && effectivelyTombstoned) continue;
                        result.Add(snap);
                    }
                    return result;
                }
            }

            public bool TryGetItem(uint itemId, out ItemWorldSnapshot item)
            {
                item = null;
                if (itemId == 0u) return false;
                lock (DataLock)
                {
                    _host.WalTx?.EnsureCommittedCutLocked();
                    if (!_host.Database.Items.TryGetValue(itemId, out ItemRecord ir) || ir == null)
                        return false;
                    item = BuildItemSnapshot(ir, out _, out _);
                    return true;
                }
            }

            public IReadOnlyList<ItemWorldSnapshot> GetNearbyItems(Guid playerId, float radiusMeters = 15f)
            {
                if (playerId == Guid.Empty) return Array.Empty<ItemWorldSnapshot>();
                lock (DataLock)
                {
                    _host.WalTx?.EnsureCommittedCutLocked();
                    if (!TryResolvePlayerPosition(playerId, out Vector3 playerPos, out Guid aboardVesselId))
                        return Array.Empty<ItemWorldSnapshot>();

                    float clampedRadius = (float.IsNaN(radiusMeters) || float.IsInfinity(radiusMeters))
                        ? 15f
                        : Math.Max(0f, Math.Min(radiusMeters, 500f));
                    double radiusSq = (double)clampedRadius * clampedRadius;

                    var result = new List<ItemWorldSnapshot>();
                    foreach (ItemRecord ir in _host.Database.Items.Values)
                    {
                        if (ir == null || ir.ItemId == 0u || ir.Placement == ItemPlacementKind.Tombstone ||
                            _host.Database.IsItemAnchoredToStoredVessel(ir)) continue;
                        ItemWorldSnapshot snap = BuildItemSnapshot(ir, out bool effectivelyTombstoned, out bool hadInvalidCoords);
                        if (effectivelyTombstoned) continue;
                        if (snap.HolderPlayerId == playerId)
                        {
                            result.Add(snap);
                            continue;
                        }
                        if (snap.HasRealPos)
                        {
                            double dx = (double)snap.RealX - playerPos.x;
                            double dy = (double)snap.RealY - playerPos.y;
                            double dz = (double)snap.RealZ - playerPos.z;
                            if (dx * dx + dy * dy + dz * dz <= radiusSq)
                                result.Add(snap);
                        }
                        else if (!hadInvalidCoords && aboardVesselId != Guid.Empty && snap.VesselId == aboardVesselId)
                        {
                            result.Add(snap);
                        }
                    }
                    return result;
                }
            }

            private bool TryResolvePlayerPosition(Guid playerId, out Vector3 realPos, out Guid aboardVesselId)
            {
                realPos = Vector3.zero;
                aboardVesselId = Guid.Empty;

                WorldClientSession sess = null;
                if (_host._onlineSessionByPlayerId.TryGetValue(playerId, out uint sid))
                    _host._sessionsById.TryGetValue(sid, out sess);

                if (sess != null && sess.Stage == PeerJoinStage.Playing)
                {
                    ushort aboardBoat = (sess.AboardBoatIndex != 0 && sess.AboardBoatIndex != ushort.MaxValue) ? sess.AboardBoatIndex : (ushort)0;
                    realPos = sess.Routing.RealPos;
                    if (aboardBoat != 0 && _host.Database.TryGetVesselByBoatIndex(aboardBoat, out VesselRecord av) && av != null)
                    {
                        aboardVesselId = av.VesselId;
                        if (realPos == Vector3.zero)
                            realPos = av.RealPos;
                    }
                    return IsFiniteVector(realPos);
                }

                if (!_host.Database.Players.TryGetValue(playerId, out PlayerRecord pr) || pr == null)
                    return false;

                if (pr.SupportKind == SupportAnchorKind.Vessel)
                {
                    VesselRecord ov = null;
                    if (pr.SupportVesselId != Guid.Empty)
                        _host.Database.Vessels.TryGetValue(pr.SupportVesselId, out ov);
                    if (ov == null && pr.SupportBoatIndex != 0 && pr.SupportBoatIndex != ushort.MaxValue)
                        _host.Database.TryGetVesselByBoatIndex(pr.SupportBoatIndex, out ov);
                    if (ov != null && !ov.IsStored)
                    {
                        aboardVesselId = ov.VesselId;
                        if (!TryTransformVesselLocal(ov, pr.SupportPos, out realPos))
                            return false;
                        return true;
                    }
                }

                realPos = pr.SupportPos;
                return IsFiniteVector(realPos);
            }

            private ItemWorldSnapshot BuildItemSnapshot(ItemRecord ir, out bool effectivelyTombstoned, out bool hadInvalidCoords)
            {
                Guid effectiveVesselId = Guid.Empty;
                ushort effectiveBoatIdx = 0;
                Guid effectiveHolderId = Guid.Empty;
                bool hasRealPos = false;
                Vector3 realPos = Vector3.zero;
                effectivelyTombstoned = ir.Placement == ItemPlacementKind.Tombstone;
                hadInvalidCoords = false;

                if (!effectivelyTombstoned)
                {
                    ItemRecord cur = ir;
                    HashSet<uint> visited = null;
                    for (int depth = 0; depth < 16 && cur != null; depth++)
                    {
                        if (cur.Placement == ItemPlacementKind.Tombstone)
                        {
                            effectivelyTombstoned = true;
                            effectiveVesselId = Guid.Empty;
                            effectiveBoatIdx = 0;
                            effectiveHolderId = Guid.Empty;
                            hasRealPos = false;
                            break;
                        }

                        if (cur.Placement == ItemPlacementKind.WorldShore)
                        {
                            effectiveVesselId = Guid.Empty;
                            effectiveBoatIdx = 0;
                            effectiveHolderId = Guid.Empty;
                            if (HasNonWorldSceneMetadata(cur.SceneKey))
                                break;
                            if (IsFiniteVector(cur.LocalPos))
                            {
                                realPos = cur.LocalPos;
                                hasRealPos = true;
                            }
                            else
                            {
                                hadInvalidCoords = true;
                            }
                            break;
                        }

                        if (cur.Placement == ItemPlacementKind.VesselDeck)
                        {
                            effectiveHolderId = Guid.Empty;
                            if (cur.VesselId != Guid.Empty &&
                                _host.Database.Vessels.TryGetValue(cur.VesselId, out VesselRecord vr) && vr != null)
                            {
                                if (vr.IsStored)
                                {
                                    effectivelyTombstoned = true;
                                    break;
                                }
                                effectiveVesselId = vr.VesselId;
                                effectiveBoatIdx = vr.BoatIndex;
                                if (TryTransformVesselLocal(vr, cur.LocalPos, out Vector3 candidate))
                                {
                                    realPos = candidate;
                                    hasRealPos = true;
                                }
                                else
                                {
                                    hadInvalidCoords = true;
                                }
                            }
                            break;
                        }

                        if (cur.Placement == ItemPlacementKind.PlayerHand || cur.Placement == ItemPlacementKind.PlayerBelt)
                        {
                            effectiveHolderId = cur.HolderPlayerId;
                            effectiveVesselId = Guid.Empty;
                            effectiveBoatIdx = 0;
                            if (cur.HolderPlayerId != Guid.Empty &&
                                TryResolvePlayerPosition(cur.HolderPlayerId, out Vector3 hPos, out Guid hVesselId))
                            {
                                realPos = hPos;
                                hasRealPos = true;
                                if (hVesselId != Guid.Empty)
                                {
                                    effectiveVesselId = hVesselId;
                                    if (_host.Database.Vessels.TryGetValue(hVesselId, out VesselRecord hvr) && hvr != null)
                                        effectiveBoatIdx = hvr.BoatIndex;
                                }
                            }
                            break;
                        }

                        if (cur.Placement == ItemPlacementKind.Container || cur.Placement == ItemPlacementKind.Fixture)
                        {
                            if (cur.ParentItemId == 0u)
                            {
                                effectiveHolderId = Guid.Empty;
                                if (cur.VesselId != Guid.Empty &&
                                    _host.Database.Vessels.TryGetValue(cur.VesselId, out VesselRecord fvr) && fvr != null)
                                {
                                    if (fvr.IsStored)
                                    {
                                        effectivelyTombstoned = true;
                                        break;
                                    }
                                    effectiveVesselId = fvr.VesselId;
                                    effectiveBoatIdx = fvr.BoatIndex;
                                    if (TryTransformVesselLocal(fvr, cur.LocalPos, out Vector3 candidate))
                                    {
                                        realPos = candidate;
                                        hasRealPos = true;
                                    }
                                    else
                                    {
                                        hadInvalidCoords = true;
                                    }
                                }
                                else if (cur.VesselId == Guid.Empty)
                                {
                                    if (HasNonWorldSceneMetadata(cur.SceneKey))
                                        break;
                                    if (IsFiniteVector(cur.LocalPos))
                                    {
                                        realPos = cur.LocalPos;
                                        hasRealPos = true;
                                    }
                                    else
                                    {
                                        hadInvalidCoords = true;
                                    }
                                }
                                break;
                            }
                            if (visited == null) visited = new HashSet<uint> { cur.ItemId };
                            if (!visited.Add(cur.ParentItemId))
                            {
                                effectivelyTombstoned = true;
                                break;
                            }
                            if (!_host.Database.Items.TryGetValue(cur.ParentItemId, out cur) || cur == null)
                            {
                                effectivelyTombstoned = true;
                                break;
                            }
                            if (depth == 15)
                            {
                                effectivelyTombstoned = true;
                                effectiveVesselId = Guid.Empty;
                                effectiveBoatIdx = 0;
                                effectiveHolderId = Guid.Empty;
                                hasRealPos = false;
                                break;
                            }
                            continue;
                        }

                        break;
                    }
                }

                if (effectiveBoatIdx == 0 && effectiveVesselId != Guid.Empty &&
                    _host.Database.Vessels.TryGetValue(effectiveVesselId, out VesselRecord resolvedVessel) && resolvedVessel != null)
                {
                    effectiveBoatIdx = resolvedVessel.BoatIndex;
                }

                return new ItemWorldSnapshot
                {
                    ItemId = ir.ItemId,
                    PrefabIndex = ir.PrefabIndex,
                    Placement = effectivelyTombstoned ? ItemPlacementKind.Tombstone : ir.Placement,
                    VesselId = effectiveVesselId,
                    BoatIndex = effectiveBoatIdx,
                    ParentItemId = ir.ParentItemId,
                    HolderPlayerId = effectiveHolderId,
                    SlotKey = ir.SlotKey,
                    Health = ir.Health,
                    Amount = ir.Amount,
                    HasRealPos = hasRealPos,
                    RealX = hasRealPos ? realPos.x : 0f,
                    RealY = hasRealPos ? realPos.y : 0f,
                    RealZ = hasRealPos ? realPos.z : 0f,
                };
            }

            private static bool TryTransformVesselLocal(VesselRecord vessel, Vector3 localPos, out Vector3 worldPos)
            {
                worldPos = Vector3.zero;
                if (vessel == null || !IsFiniteVector(vessel.RealPos) || !IsFiniteVector(localPos))
                    return false;
                Quaternion normRot = NormalizeSafe(vessel.Rot);
                Vector3 candidate = vessel.RealPos + (normRot * localPos);
                if (!IsFiniteVector(candidate))
                    return false;
                worldPos = candidate;
                return true;
            }

            private static Quaternion NormalizeSafe(Quaternion q)
            {
                if (float.IsNaN(q.x) || float.IsInfinity(q.x) ||
                    float.IsNaN(q.y) || float.IsInfinity(q.y) ||
                    float.IsNaN(q.z) || float.IsInfinity(q.z) ||
                    float.IsNaN(q.w) || float.IsInfinity(q.w))
                {
                    return Quaternion.identity;
                }
                double lenSq = (double)q.x * q.x + (double)q.y * q.y + (double)q.z * q.z + (double)q.w * q.w;
                if (lenSq <= 1e-10 || double.IsNaN(lenSq) || double.IsInfinity(lenSq))
                    return Quaternion.identity;
                float inv = (float)(1.0 / Math.Sqrt(lenSq));
                return new Quaternion(q.x * inv, q.y * inv, q.z * inv, q.w * inv);
            }

            private static bool IsFiniteVector(Vector3 v)
            {
                return !float.IsNaN(v.x) && !float.IsInfinity(v.x) &&
                       !float.IsNaN(v.y) && !float.IsInfinity(v.y) &&
                       !float.IsNaN(v.z) && !float.IsInfinity(v.z);
            }
        }

        private sealed class ScopedServerPluginContext : ISailwindServerContext, ISailwindServerCrewRegistrar
        {
            private readonly WorldServerHost _host;
            private readonly ISailwindServerPlugin _plugin;
            private readonly ScopedServerWorldView _world;

            public ScopedServerPluginContext(WorldServerHost host, ISailwindServerPlugin plugin)
            {
                _host = host;
                _plugin = plugin;
                string validatedGuid = plugin?.PluginGuid ?? "";
                _world = new ScopedServerWorldView(host, validatedGuid);
            }

            public long CurrentServerTick => _host.WalTx.CaptureCommitted(db => db.ServerTick);
            public int GameDay => _host.WalTx.CaptureCommitted(db => db.GameDay);
            public float TimeOfDay => _host.WalTx.CaptureCommitted(db => db.TimeOfDay);
            public string WorldId => _host.WalTx.CaptureCommitted(db => db.WorldId ?? "");
            public IServerModStateAccessor State => _host.ModApi;
            public ISailwindServerWorldView World => _world;

            public void RegisterModEndpoint(string modGuid, ushort schemaVersion, IServerModEndpoint handler)
            {
                RegisteredServerPlugin owner = _host.PluginHost.FindOwnerByPlugin(_plugin);
                _host.PluginHost.RegisterEndpoint(owner, modGuid, schemaVersion, handler);
            }

            public void RegisterCrewObserver(ISailwindServerCrewObserver observer)
            {
                RegisteredServerPlugin owner = _host.PluginHost.FindOwnerByPlugin(_plugin);
                _host.PluginHost.RegisterCrewObserver(owner, observer);
            }

            private static bool IsReservedPluginPacket(uint modId, ushort messageId) =>
                modId == 0u ||
                modId == ModStateStore.SystemPeerDirectoryModId ||
                modId == SystemServerEndpointsModId ||
                messageId == ModConsumable.RequestId ||
                messageId == ModConsumable.ResponseId || messageId == ModWorldOperationWire.RequestId ||
                messageId == ModWorldOperationWire.ResponseId;

            public void SendModPacketToPeer(uint targetNetId, uint modId, ushort messageId, byte[] payload, bool reliable = true)
            {
                if (targetNetId == 0u || IsReservedPluginPacket(modId, messageId)) return;
                if (!_host._sessionsByNetId.TryGetValue(targetNetId, out WorldClientSession sess) || sess.Stage != PeerJoinStage.Playing)
                    return;
                if (!HasModId(sess.ModApis, modId))
                    return;
                byte[] safePayload = payload ?? Array.Empty<byte>();
                if (reliable)
                {
                    if (safePayload.Length > ModPacketReliableMsg.MaxPayloadBytes) return;
                    _host._transport.SendToPeer(sess.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new ModPacketReliableMsg
                    {
                        RoutingTarget = ModRoutingTarget.ToSpecificPlayer,
                        Flags = 0,
                        ModId = modId,
                        MessageId = messageId,
                        PeerNetId = 1u,
                        Payload = safePayload,
                    });
                }
                else
                {
                    if (safePayload.Length > ModPacketUnreliableMsg.MaxPayloadBytes) return;
                    _host._transport.SendToPeer(sess.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.Unreliable, new ModPacketUnreliableMsg
                    {
                        RoutingTarget = ModRoutingTarget.ToSpecificPlayer,
                        Flags = 0,
                        ModId = modId,
                        MessageId = messageId,
                        PeerNetId = 1u,
                        ServerTick = unchecked((uint)_host.Database.ServerTick),
                        Payload = safePayload,
                    });
                }
            }

            public void BroadcastModPacket(uint modId, ushort messageId, byte[] payload, bool reliable = true, uint bubbleId = 0u)
            {
                if (IsReservedPluginPacket(modId, messageId)) return;
                byte[] safePayload = payload ?? Array.Empty<byte>();
                if (reliable && safePayload.Length > ModPacketReliableMsg.MaxPayloadBytes) return;
                if (!reliable && safePayload.Length > ModPacketUnreliableMsg.MaxPayloadBytes) return;

                foreach (WorldClientSession sess in _host._sessionsByNetId.Values)
                {
                    if (sess.Stage != PeerJoinStage.Playing) continue;
                    if (bubbleId != 0u && sess.Routing.BubbleId != bubbleId) continue;
                    if (!HasModId(sess.ModApis, modId)) continue;

                    if (reliable)
                    {
                        _host._transport.SendToPeer(sess.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new ModPacketReliableMsg
                        {
                            RoutingTarget = bubbleId != 0u ? ModRoutingTarget.ToBubbleMembers : ModRoutingTarget.ToAllSessionPeers,
                            Flags = ModPacketReliableMsg.FlagRequireSchemaMatch,
                            ModId = modId,
                            MessageId = messageId,
                            PeerNetId = 1u,
                            Payload = safePayload,
                        });
                    }
                    else
                    {
                        _host._transport.SendToPeer(sess.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.Unreliable, new ModPacketUnreliableMsg
                        {
                            RoutingTarget = bubbleId != 0u ? ModRoutingTarget.ToBubbleMembers : ModRoutingTarget.ToAllSessionPeers,
                            Flags = ModPacketUnreliableMsg.FlagRequireSchemaMatch,
                            ModId = modId,
                            MessageId = messageId,
                            PeerNetId = 1u,
                            ServerTick = unchecked((uint)_host.Database.ServerTick),
                            Payload = safePayload,
                        });
                    }
                }
            }

            public IReadOnlyList<PeerSessionSnapshot> GetOnlinePeers() => _host.WalTx.CaptureCommitted(_ => CaptureOnlinePeers());

            private IReadOnlyList<PeerSessionSnapshot> CaptureOnlinePeers()
            {
                var list = new List<PeerSessionSnapshot>();
                foreach (WorldClientSession s in _host._sessionsByNetId.Values)
                {
                    if (s.Stage == PeerJoinStage.Playing)
                        list.Add(_host.BuildPeerSnapshot(s));
                }
                return list;
            }

            public bool TryGetPeerByNetId(uint netId, out PeerSessionSnapshot peer)
            {
                peer = _host.WalTx.CaptureCommitted(_ => _host._sessionsByNetId.TryGetValue(netId, out WorldClientSession s) &&
                    s.Stage == PeerJoinStage.Playing ? _host.BuildPeerSnapshot(s) : null);
                return peer != null;
            }

            public bool TryGetVesselOwnerCrew(Guid vesselId, out Guid crewId)
            {
                Guid? owner = _host.WalTx.CaptureCommitted(db => db.Vessels.TryGetValue(vesselId, out VesselRecord vr)
                    ? (Guid?)vr.OwnerCrewId : null);
                crewId = owner.GetValueOrDefault();
                return owner.HasValue;
            }

            public bool IsPlayerInVesselCrew(Guid vesselId, Guid playerId)
            {
                return _host.WalTx.CaptureCommitted(db => db.Vessels.TryGetValue(vesselId, out VesselRecord vr) &&
                    db.Players.TryGetValue(playerId, out PlayerRecord pr) && vr.OwnerCrewId != Guid.Empty && vr.OwnerCrewId == pr.CrewId);
            }

            public void KickPeer(uint netId, string reason)
            {
                if (_host._sessionsByNetId.TryGetValue(netId, out WorldClientSession sess))
                {
                    string safeReason = string.IsNullOrWhiteSpace(reason) ? "Disconnected by server plugin." : SanitizeForLog(reason, 128);
                    _host._transport.DisconnectPeer(sess.SessionId, RejectReason.SessionLocked, safeReason);
                    _host.OnPeerDisconnected(sess.SessionId, "plugin-kick");
                }
            }

            public void BanPlayer(Guid playerId, string reason)
            {
                _host.BanPlayerExternal(playerId, string.IsNullOrWhiteSpace(reason) ? "Banned by server plugin." : reason);
            }

            public void LogInfo(string message) => _host.EmitLog("[Plugin:" + SanitizeForLog(_plugin.PluginGuid, 48) + "] " + SanitizeForLog(message, 256));
            public void LogWarning(string message) => _host.EmitLog("[Plugin:" + SanitizeForLog(_plugin.PluginGuid, 48) + "][WARN] " + SanitizeForLog(message, 256));
        }
    }
}
