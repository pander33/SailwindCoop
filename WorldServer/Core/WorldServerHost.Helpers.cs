using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        private struct RecentShopTakenEntry
        {
            public long ExpiresAtLogicMs;
            public int PrefabIndex;
            public Vector3 Pos;
        }

        private sealed class PendingCrewInvite
        {
            public uint InviteId;
            public Guid FromPlayerId;
            public string FromPlayerName = "";
            public Guid TargetPlayerId;
            public Guid CrewId;
            public long ExpiresAtMs;
        }

        private sealed class PeerPrewarmState
        {
            public readonly HashSet<ushort> SentBoats = new HashSet<ushort>();
            public bool WasLeader;
            public uint WaveSourceBubbleId;
            public uint WaveTargetLeaderNetId;
            public bool WaveHasCycle;
            public int WavePhaseCount;
        }

        private const float MaxTelemetryWindMps = 250f;
        private const long LiveWindTtlMs = 15000L;

        private sealed class BubbleWaveState
        {
            public float[] Phases = Array.Empty<float>();
            public WaveCycleDto Cycle = new WaveCycleDto { CurrentTime = -1f };
            public bool HasCycle;
            public bool HasWind;
            public Vector3 LiveWind;
            public uint WindLeaderNetId;
            public long LastWindLogicMs;
        }

        private struct AuthorizedRefitLease
        {
            public long ExpiryLogicMs;
            public Guid VesselId;
            public Guid OwnerCrewId;
        }

        private static ulong RefitLeaseKey(uint bubbleId, ushort boatIndex) => ((ulong)bubbleId << 16) | boatIndex;

        public void GetEmbeddedClientFlushCounters(Guid playerId, out long bubbleCheckpointsApplied, out long charStatesApplied)
        {
            bubbleCheckpointsApplied = 0L;
            charStatesApplied = 0L;
            if (playerId == Guid.Empty)
                return;
            foreach (WorldClientSession sess in _sessionsById.Values)
            {
                if (sess != null && sess.PlayerId == playerId && sess.Stage == PeerJoinStage.Playing)
                {
                    bubbleCheckpointsApplied = sess.BubbleCheckpointsApplied;
                    charStatesApplied = sess.CharStatesApplied;
                    return;
                }
            }
        }

        private void InvalidateRefitLeasesForBoat(ushort boatIndex)
        {
            if (_authorizedRefitLeases.Count == 0) return;
            long nowMs = CurrentLogicMs();
            var toRemove = new List<ulong>();
            foreach (var kv in _authorizedRefitLeases)
            {
                ushort keyBoat = (ushort)(kv.Key & 0xFFFFUL);
                if ((boatIndex != 0 && keyBoat == boatIndex) || kv.Value.ExpiryLogicMs < nowMs)
                    toRemove.Add(kv.Key);
            }
            for (int i = 0; i < toRemove.Count; i++)
                _authorizedRefitLeases.Remove(toRemove[i]);
        }

        private void PruneOrphanedRefitLeases()
        {
            if (_authorizedRefitLeases.Count == 0) return;
            long nowMs = CurrentLogicMs();
            var toRemove = new List<ulong>();
            foreach (var kv in _authorizedRefitLeases)
            {
                if (kv.Value.ExpiryLogicMs < nowMs ||
                    !Database.Vessels.TryGetValue(kv.Value.VesselId, out VesselRecord vr) ||
                    vr == null ||
                    vr.OwnerCrewId != kv.Value.OwnerCrewId)
                {
                    toRemove.Add(kv.Key);
                }
            }
            for (int i = 0; i < toRemove.Count; i++)
                _authorizedRefitLeases.Remove(toRemove[i]);
        }

        private PauseStateMsg BuildPauseStateMsg() => new PauseStateMsg
        {
            Revision = _pauseRevision,
            Reasons = _paused ? WorldPauseReason.Manual : WorldPauseReason.None,
            HostTimeScale = _paused ? 0f : 1f,
        };

        private void EmitLog(string message)
        {
            if (string.IsNullOrEmpty(message)) return;
            try { LogSink?.Invoke(message); } catch { }
        }

        private static string SanitizeForLog(string value, int maxLen = 48)
        {
            if (string.IsNullOrEmpty(value)) return "";
            var sb = new StringBuilder(Math.Min(value.Length, maxLen));
            for (int i = 0; i < value.Length && sb.Length < maxLen; i++)
            {
                char c = value[i];
                sb.Append(char.IsControl(c) ? ' ' : c);
            }
            return sb.ToString().Trim();
        }

        private void SaveConfigSafe()
        {
            try
            {
                string savePath = Config.ResolveSavePath(_worldDir);
                bool hasExisting = File.Exists(savePath) || File.Exists(savePath + ".bak");
                if (string.IsNullOrWhiteSpace(Config.ConfigFilePath) && !hasExisting)
                    return;

                if (hasExisting)
                {
                    string rawJson = AtomicSaveFile.Read(savePath, s =>
                    {
                        using (var r = new StreamReader(s, Encoding.UTF8))
                        {
                            return r.ReadToEnd();
                        }
                    }, out _);
                    Dictionary<string, object> map = SimpleJson.ParseObject(rawJson);
                    if (!string.IsNullOrEmpty(Config.WorldId))
                        map["WorldId"] = Config.WorldId;
                    if ((Config.AdminIds != null && Config.AdminIds.Count > 0) || map.ContainsKey("AdminIds"))
                        map["AdminIds"] = new List<string>(Config.AdminIds ?? new List<string>());
                    if ((Config.WhitelistIds != null && Config.WhitelistIds.Count > 0) || map.ContainsKey("WhitelistIds"))
                        map["WhitelistIds"] = new List<string>(Config.WhitelistIds ?? new List<string>());
                    if ((Config.BlacklistIds != null && Config.BlacklistIds.Count > 0) || map.ContainsKey("BlacklistIds"))
                        map["BlacklistIds"] = new List<string>(Config.BlacklistIds ?? new List<string>());

                    byte[] patchedBytes = Encoding.UTF8.GetBytes(SimpleJson.SerializeObject(map));
                    AtomicSaveFile.Write(savePath, s => s.Write(patchedBytes, 0, patchedBytes.Length), preserveBackup: false);
                }
                else
                {
                    Config.Save(savePath);
                }
            }
            catch (Exception ex)
            {
                EmitLog("Failed to save server.config.json: " + SanitizeForLog(ex.Message, 120));
            }
        }

        private static string UnwrapQuotes(string token)
        {
            string s = token != null ? token.Trim() : "";
            if (s.Length >= 2 && s[0] == '"' && s[s.Length - 1] == '"')
                s = s.Substring(1, s.Length - 2).Trim();
            return s;
        }

        private bool TryResolveTargetIdentifier(string token, out string resolvedId, out string error)
        {
            resolvedId = "";
            error = "";
            string trimmed = UnwrapQuotes(token);
            if (trimmed.Length == 0)
            {
                error = "Missing identifier.";
                return false;
            }

            bool parsedAsMissingNetId = false;
            uint missingNetId = 0;
            if (uint.TryParse(trimmed, out uint nid) && trimmed.Length <= 10)
            {
                if (_sessionsByNetId.TryGetValue(nid, out WorldClientSession sess) && sess.PlayerId != Guid.Empty)
                {
                    resolvedId = sess.PlayerId.ToString("N");
                    return true;
                }
                parsedAsMissingNetId = true;
                missingNetId = nid;
            }

            if (IdentityStore.TryNormalizePersistentIdentifier(trimmed, out string normalized))
            {
                resolvedId = normalized;
                return true;
            }

            var nameMatches = new List<Guid>();
            var seenOnlinePids = new HashSet<Guid>();
            foreach (var sess in _sessionsById.Values)
            {
                Guid effPid = sess.EffectivePlayerId;
                string effName = sess.EffectivePlayerName;
                if (effPid != Guid.Empty &&
                    !string.IsNullOrEmpty(effName) &&
                    string.Equals(effName, trimmed, StringComparison.OrdinalIgnoreCase) &&
                    seenOnlinePids.Add(effPid))
                {
                    nameMatches.Add(effPid);
                }
            }
            if (nameMatches.Count == 1)
            {
                resolvedId = nameMatches[0].ToString("N");
                return true;
            }
            if (nameMatches.Count > 1)
            {
                error = "Multiple online players match \"" + SanitizeForLog(trimmed) + "\"; specify NetId or PlayerId.";
                return false;
            }

            var knownMatches = new List<PlayerRecord>();
            foreach (var pr in Database.Players.Values)
            {
                if (pr != null && pr.PlayerId != Guid.Empty && string.Equals(pr.Name, trimmed, StringComparison.OrdinalIgnoreCase))
                    knownMatches.Add(pr);
            }
            if (knownMatches.Count == 1)
            {
                resolvedId = knownMatches[0].PlayerId.ToString("N");
                return true;
            }
            if (knownMatches.Count > 1)
            {
                error = "Multiple known players match \"" + SanitizeForLog(trimmed) + "\"; specify PlayerId GUID.";
                return false;
            }

            error = parsedAsMissingNetId
                ? ("No online player with NetId " + missingNetId + ".")
                : ("Unknown identifier \"" + SanitizeForLog(trimmed) + "\". Use an online NetId, PlayerId GUID, or 64-char public key.");
            return false;
        }

        internal static bool HasExistingCheckpointArtifacts(string worldDir)
        {
            if (File.Exists(Path.Combine(worldDir, "current.manifest")) ||
                File.Exists(Path.Combine(worldDir, "current.manifest.bak")) ||
                File.Exists(Path.Combine(worldDir, "previous.manifest")) ||
                File.Exists(Path.Combine(worldDir, "previous.manifest.bak")))
                return true;
            string gensDir = Path.Combine(worldDir, "generations");
            try
            {
                if (Directory.Exists(gensDir) &&
                    (Directory.GetDirectories(gensDir).Length > 0 || Directory.GetFiles(gensDir).Length > 0))
                    return true;
            }
            catch { }

            string opsDir = Path.Combine(worldDir, "operations");
            try
            {
                if (Directory.Exists(opsDir) && Directory.GetFiles(opsDir, "*.journal").Length > 0)
                    return true;
            }
            catch { }

            return false;
        }
    }
}
