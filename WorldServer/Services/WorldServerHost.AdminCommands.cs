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
        // Set only by the embedding client; never persisted or inferred from an address or token.
        internal Guid EmbeddedOwnerPlayerId { private get; set; }

        // Read-only: report contracts, never raw values, addresses, identities or per-client state.
        private string ExplainModApi(string guid)
        {
            if (!ModIdHasher.IsValidModGuid(guid)) return "Usage: modapi explain <modGuid>";
            uint id = ModIdHasher.ComputeModId(guid);
            ModRegistrationRecord pin = ModCompat == null ? null : Array.Find(ModCompat.GetPinnedModApisSnapshot(),
                p => p.ModId == id && string.Equals(p.ModGuid, guid, StringComparison.OrdinalIgnoreCase));
            bool inventoryPin = ModCompat != null && Array.Exists(ModCompat.GetPinnedCapabilitiesSnapshot(),
                p => p != null && string.Equals(p.Guid, guid, StringComparison.OrdinalIgnoreCase));
            ushort endpoint = 0;
            if (PluginHost != null) PluginHost.HasEndpoint(id, out endpoint);
            int online = 0, negotiated = 0, content = 0, incompatible = 0;
            var schemas = new SortedSet<ushort>();
            var policies = new SortedSet<ModRequirementPolicy>();
            foreach (WorldClientSession session in _sessionsByNetId.Values)
            {
                if (session.Stage != PeerJoinStage.Playing) continue;
                online++;
                ModRegistrationRecord declared = Array.Find(session.ModApis ?? Array.Empty<ModRegistrationRecord>(),
                    r => r != null && r.ModId == id && string.Equals(r.ModGuid, guid, StringComparison.OrdinalIgnoreCase));
                if (declared == null) continue;
                NegotiatedModApiEntry active = Array.Find(session.EffectiveModApis ?? Array.Empty<NegotiatedModApiEntry>(),
                    e => e != null && e.ModId == id && e.SchemaVersion == declared.SchemaVersion &&
                        e.Requirement == declared.Requirement);
                if (active == null) { incompatible++; continue; }
                negotiated++;
                schemas.Add(active.SchemaVersion);
                policies.Add(active.Requirement);
                if ((active.NegotiatedFlags & ModConsumable.WorldContentNegotiatedFlag) != 0u) content++;
                if ((endpoint != 0 && endpoint != active.SchemaVersion) ||
                    (pin != null && (pin.SchemaVersion != active.SchemaVersion || pin.Requirement != active.Requirement)))
                    incompatible++;
            }
            string status = incompatible > 0 || schemas.Count > 1 || (pin != null && endpoint != 0 && pin.SchemaVersion != endpoint)
                ? "Mismatch" : negotiated > 0 ? "Negotiated" : pin != null ? "Pinned" : endpoint != 0 ? "EndpointOnly" : "NotRegistered";
            return "ModApi " + guid + ": " + status + " protocol=" + Protocol.Version +
                " serverAPI=" + Server.Contracts.PluginMetadata.CurrentApiVersion +
                " inventoryPin=" + inventoryPin + " apiPin=" + (pin == null ? "none" : pin.Requirement + "/" + pin.SchemaVersion) +
                " schemas=" + (schemas.Count == 0 ? "none" : string.Join(",", schemas)) +
                " policies=" + (policies.Count == 0 ? "none" : string.Join(",", policies)) +
                " endpointSchema=" + endpoint + " negotiated=" + negotiated + "/" + online + " worldContent=" + content;
        }

        // The world keeps a required mod after RequiredModGuids changes hands, so dropping one is an explicit act.
        private string ReleaseModApi(string guid)
        {
            if (!ModIdHasher.IsValidModGuid(guid)) return "Usage: modapi release <modGuid>";
            switch (ModCompat?.ReleasePinnedMod(guid))
            {
                case ServerModCompatCoordinator.ModReleaseResult.InUse:
                    return "Mod " + guid + " is in use by an online player. Release it when they have left.";
                case ServerModCompatCoordinator.ModReleaseResult.Released:
                    ConfigureWorldPrefabs(ModSharing?.GetSnapshot(CurrentLogicMs()));
                    bool saved = WriteAndPruneCheckpoint(adminBaseline: true) != null;
                    return "Released " + guid + "." +
                        (ServerModCompatCoordinator.ConfigNames(Config, guid)
                            ? " It is still listed in RequiredModGuids; the next player who has it sets the new version." : "") +
                        (saved ? "" : " Warning: the change is not saved yet; run save.");
                default:
                    return "Mod " + guid + " is not pinned in this world.";
            }
        }

        private void HandleAdminEnvelope(WorldClientSession session, WorldAdminEnvelopeMsg msg)
        {
            if (AdminWorkbenchWire.IsSubtype(msg.SubType) || msg.SubType==AdminQuarantineWire.ProjectionSubtype) return; // typed route owns these numbers
            if (msg.SubType == (ushort)WorldAdminSubType.VanillaExchange)
            {
                HandleVanillaExchange(session, msg);
                return;
            }
            if (msg.SubType == (ushort)WorldAdminSubType.VanillaExchangeResult) return;
            if (msg.SubType == (ushort)WorldAdminSubType.EconomyOfficePayWages)
            {
                RouteOfficeWages(session, msg);
                return;
            }
            if (msg.SubType == (ushort)WorldAdminSubType.EconomyOfficeWagesOrder)
            {
                RouteOfficeWagesOrder(session, msg);
                return;
            }
            if (msg.SubType == (ushort)WorldAdminSubType.EconomyOfficeWagesProposal)
            {
                FinishOfficeWagesOrder(session, msg);
                return;
            }
            if (msg.SubType == (ushort)WorldAdminSubType.EconomyOfficeWagesResult) return; // server only
            string raw = msg.Payload != null && msg.Payload.Length > 0 ? Encoding.UTF8.GetString(msg.Payload) : "";
            string token = "";
            string arg = raw;
            if (raw.StartsWith("token:", StringComparison.Ordinal))
            {
                int nl = raw.IndexOf('\n');
                if (nl >= 0)
                {
                    token = raw.Substring(6, nl - 6).Trim();
                    arg = nl + 1 < raw.Length ? raw.Substring(nl + 1) : "";
                }
                else
                {
                    token = raw.Substring(6).Trim();
                    arg = "";
                }
            }

            bool isInProc = !string.IsNullOrEmpty(session.Endpoint) &&
                            session.Endpoint.StartsWith("inproc:", StringComparison.OrdinalIgnoreCase);
            bool isIdentityAdmin = isInProc || Identity.IsAdmin(session.PlayerId, session.IdentityPubKeyHex, "");
            bool limited = !isIdentityAdmin && token.Length != 0 &&
                _adminTokenFailures.IsBlocked(session.Endpoint, CurrentLogicMs());
            bool authorized = isIdentityAdmin ||
                !limited && Identity.IsAdmin(session.PlayerId, session.IdentityPubKeyHex, token);
            if (!isIdentityAdmin && !limited && token.Length != 0)
            {
                if (authorized) _adminTokenFailures.RecordSuccess(session.Endpoint);
                else _adminTokenFailures.RecordFailure(session.Endpoint, CurrentLogicMs());
            }
            if (!authorized)
            {
                _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new WorldAdminEnvelopeMsg
                {
                    SubType = (ushort)WorldAdminSubType.CommandResult,
                    Payload = Encoding.UTF8.GetBytes(limited
                        ? JoinAttemptLimiter.BlockedText : "Unauthorized: admin privileges required."),
                });
                return;
            }

            EmitLog("Remote admin [" + SanitizeForLog(session.PlayerName) + " NetId=" + session.NetId + "]: " +
                (WorldAdminSubType)msg.SubType +
                (string.IsNullOrWhiteSpace(arg) ? "" : " " + SanitizeForLog(arg, 64)));

            string replyText;
            Action postReplyAction = null;
            switch ((WorldAdminSubType)msg.SubType)
            {
                case WorldAdminSubType.None:
                {
                    string normalizedCmd = arg != null ? arg.TrimStart() : "";
                    if (!isIdentityAdmin &&
                        (normalizedCmd.StartsWith("op ", StringComparison.OrdinalIgnoreCase) ||
                         normalizedCmd.StartsWith("deop ", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(normalizedCmd, "op", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(normalizedCmd, "deop", StringComparison.OrdinalIgnoreCase) ||
                         normalizedCmd.StartsWith("debug ", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(normalizedCmd, "debug", StringComparison.OrdinalIgnoreCase)))
                    {
                        replyText = "Denied: only operators in AdminIds or console can run op/deop/debug.";
                    }
                    else
                    {
                        replyText = ExecuteAdminCommandCore(arg, session.SessionId, out postReplyAction);
                    }
                    break;
                }
                case WorldAdminSubType.StatusQuery:
                    replyText = ExecuteAdminCommandCore("status", session.SessionId, out postReplyAction);
                    break;
                case WorldAdminSubType.SaveNow:
                    replyText = ExecuteAdminCommandCore("save", session.SessionId, out postReplyAction);
                    break;
                case WorldAdminSubType.Drain:
                    replyText = ExecuteAdminCommandCore("drain", session.SessionId, out postReplyAction);
                    break;
                case WorldAdminSubType.Kick:
                    replyText = ExecuteAdminCommandCore("kick " + arg, session.SessionId, out postReplyAction);
                    break;
                case WorldAdminSubType.Ban:
                    replyText = ExecuteAdminCommandCore("ban " + arg, session.SessionId, out postReplyAction);
                    break;
                case WorldAdminSubType.ImportOwner:
                {
                    if (!isIdentityAdmin)
                    {
                        replyText = "Denied: only operators in AdminIds or console can register owner identity.";
                        break;
                    }
                    string pid = session.PlayerId != Guid.Empty ? session.PlayerId.ToString("N") : "";
                    if (string.IsNullOrEmpty(pid))
                        replyText = "Owner identity unavailable.";
                    else
                        replyText = TryCommitAccessChange(nameof(ServerConfig.AdminIds), pid, true, out _, out string note)
                            ? "Owner identity registered: " + pid + note
                            : note;
                    break;
                }
                case WorldAdminSubType.PauseToggle:
                    replyText = ExecuteAdminCommandCore("pause " + arg, session.SessionId, out postReplyAction);
                    break;
                default:
                    replyText = "Unsupported admin envelope subtype: " + msg.SubType;
                    break;
            }
            _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new WorldAdminEnvelopeMsg
            {
                SubType = (ushort)WorldAdminSubType.CommandResult,
                Payload = Encoding.UTF8.GetBytes(replyText ?? ""),
            });
            postReplyAction?.Invoke();
        }

        public string ExecuteAdminCommand(string commandLine)
        {
            string reply = ExecuteAdminCommandCore(commandLine, callerSessionId: null, out Action postReplyAction);
            postReplyAction?.Invoke();
            return reply;
        }

        internal const string NativeMarketRewindError =
            "Cannot rewind the calendar while the native Economy Overhaul market is active.";
        internal bool CanEditCalendarDay(int day) =>
            day >= Database.GameDay || ModCompat?.HasNativeMarketContinuation != true;

        private string ExecuteDebugAdminCommand(string arg, uint? callerSessionId)
        {
            string[] parts = string.IsNullOrWhiteSpace(arg)
                ? Array.Empty<string>()
                : arg.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            string action = parts.Length > 0 ? parts[0].ToLowerInvariant() : "";
            if (action == "time")
            {
                if (parts.Length < 2 ||
                    !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double hours) ||
                    double.IsNaN(hours) || double.IsInfinity(hours) || Math.Abs(hours) > 24.0 * 365.0)
                    return "Usage: debug time <hours>";
                double total = Database.GameDay * 24.0 + Database.TimeOfDay + hours;
                if (total < 24.0) return "Time cannot go before day 1.";
                double targetDay = Math.Floor(total / 24.0);
                if (targetDay >= int.MaxValue) return "The selected calendar day is outside the supported range.";
                int day = (int)targetDay;
                if (!CanEditCalendarDay(day)) return NativeMarketRewindError;
                ApplyAdminCalendarChange(day, (float)(total - day * 24.0), publishDayChange: false);
                EmitLog("[Admin] Debug time " + (hours >= 0.0 ? "+" : "") + hours.ToString("0.##", CultureInfo.InvariantCulture) + " h.");
                return "Time advanced by " + hours.ToString("0.##", CultureInfo.InvariantCulture) + " h.";
            }
            if (action == "storm")
            {
                if (!callerSessionId.HasValue ||
                    !_sessionsById.TryGetValue(callerSessionId.Value, out WorldClientSession adminSess) ||
                    adminSess == null || adminSess.Stage != PeerJoinStage.Playing)
                    return "Usage: debug storm (in-game admin only).";
                if (!Clusterer.CurrentBubbles.TryGetValue(adminSess.Routing.BubbleId, out ActiveBubble bubble) ||
                    bubble == null ||
                    !_sessionsByNetId.TryGetValue(bubble.LeaderNetId, out WorldClientSession leaderSess) ||
                    leaderSess == null || leaderSess.Stage != PeerJoinStage.Playing)
                    return "No bubble leader for the storm request.";
                if (!IsFinite(adminSess.Routing.RealPos))
                    return "Invalid position for the storm request.";
                SendAdminStormRequest(leaderSess.SessionId, adminSess.Routing.RealPos);
                return "Storm requested at the admin's position.";
            }
            if (action == "tp" || action == "tp-confirm")
            {
                if (!callerSessionId.HasValue ||
                    !_sessionsById.TryGetValue(callerSessionId.Value, out WorldClientSession adminSess) ||
                    adminSess == null || adminSess.Stage != PeerJoinStage.Playing)
                    return "Usage: debug tp <portIndex> <boatIndex> (in-game admin only).";
                if (parts.Length < 2 || !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int portIndex) ||
                    portIndex < 0 || portIndex > short.MaxValue ||
                    !(Ports != null ? Ports.TryGetPort(portIndex, out _) : WorldPortCatalog.TryGetPort(portIndex, out _)) ||
                    (parts.Length >= 3 && (!int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int boatArg) || boatArg < 0 || boatArg > ushort.MaxValue)))
                    return "Usage: debug tp <portIndex> <boatIndex>";
                int boatIndex = parts.Length >= 3
                    ? int.Parse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture)
                    : 0;
                // New clients wait for a personal lifecycle response, never a request-id-zero
                // broadcast for someone else. Older servers reject tp-confirm without moving.
                uint requestId = 0u;
                if (action == "tp-confirm" && (parts.Length != 4 ||
                    !uint.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out requestId) ||
                    requestId < 0x80000000u))
                    return "Invalid teleport request id.";
                HandleRecoverVesselRequest(adminSess, new RecoverVesselRequestMsg
                {
                    Mode = boatIndex > 0 ? RecoverVesselRequestMsg.ModePlayerAndVesselAboard : RecoverVesselRequestMsg.ModePlayerOnly,
                    BoatIndex = (ushort)Math.Max(0, boatIndex),
                    DestinationPortIndex = (ushort)portIndex,
                    ClientRequestId = requestId,
                }, CurrentLogicMs(), adminOverride: true);
                if (RequiresDurableRescue) return LegacyRescueUnavailable;
                EmitLog("[Admin] Debug teleport requested by \"" + SanitizeForLog(adminSess.PlayerName, 40) + "\" to port #" + portIndex +
                    (boatIndex > 0 ? " with vessel #" + boatIndex : " on foot") + ".");
                return "Teleport requested to port #" + portIndex + ".";
            }
            return "Usage: debug time <hours> | debug storm | debug tp <portIndex> <boatIndex>";
        }

        private string ExecuteAdminCommandCore(string commandLine, uint? callerSessionId, out Action postReplyAction)
        {
            lock (WalTx.SyncRoot)
                return ExecuteCommittedAdminCommand(commandLine, callerSessionId, out postReplyAction);
        }

        public bool PassOutRecoverToPort => Config.PassOutRecoverToPort;

        internal bool TrySetEmbeddedPassOutRecoverToPort(bool? recoverToPort, out bool effective)
        {
            effective = Config.PassOutRecoverToPort;
            if (!CanPumpEmbeddedWorld || PreparingStop || RequiresStorageRecovery || Wal.HasOpenFrame)
                return false;
            bool next;
            lock (WalTx.SyncRoot)
            {
                if (!CanPumpEmbeddedWorld || PreparingStop || RequiresStorageRecovery || Wal.HasOpenFrame)
                {
                    effective = Config.PassOutRecoverToPort;
                    return false;
                }
                next = recoverToPort ?? !Config.PassOutRecoverToPort;
                ApplyPassOutModeChangeLocked(next, out _);
                effective = Config.PassOutRecoverToPort;
            }
            return CanPumpEmbeddedWorld && !PreparingStop && !RequiresStorageRecovery && effective == next;
        }

        private void ApplyPassOutModeChangeLocked(bool nextRecoverToPort, out string note)
        {
            note = "";
            if (Config.PassOutRecoverToPort == nextRecoverToPort)
                return;
            Config.PassOutRecoverToPort = nextRecoverToPort;
            note = SaveLiveRuleLocked(nameof(ServerConfig.PassOutRecoverToPort), nextRecoverToPort);
            BroadcastCrewRosterToAllPlaying();
            EmitLog("[Config] PassOutRecoverToPort=" + Config.PassOutRecoverToPort +
                (Config.PassOutRecoverToPort ? " (recover to port like vanilla)" : " (wake on boat)") + note);
        }

        public bool ShopsOpenAtNight => Config.ShopsOpenAtNight;

        internal bool TrySetEmbeddedShopsOpenAtNight(bool? open, out bool effective)
        {
            effective = Config.ShopsOpenAtNight;
            if (!CanPumpEmbeddedWorld || PreparingStop || RequiresStorageRecovery || Wal.HasOpenFrame)
                return false;
            bool next;
            lock (WalTx.SyncRoot)
            {
                if (!CanPumpEmbeddedWorld || PreparingStop || RequiresStorageRecovery || Wal.HasOpenFrame)
                {
                    effective = Config.ShopsOpenAtNight;
                    return false;
                }
                next = open ?? !Config.ShopsOpenAtNight;
                ApplyShopsOpenAtNightLocked(next, out _);
                effective = Config.ShopsOpenAtNight;
            }
            return CanPumpEmbeddedWorld && !PreparingStop && !RequiresStorageRecovery && effective == next;
        }

        private string ShopsOpenAtNightText => "ShopsOpenAtNight=" + Config.ShopsOpenAtNight +
            (Config.ShopsOpenAtNight ? " (open all night)" : " (closed 18:00-07:00 like vanilla)");

        private void ApplyShopsOpenAtNightLocked(bool open, out string note)
        {
            note = "";
            if (Config.ShopsOpenAtNight == open)
                return;
            Config.ShopsOpenAtNight = open;
            note = SaveLiveRuleLocked(nameof(ServerConfig.ShopsOpenAtNight), open);
            BroadcastCrewRosterToAllPlaying();
            EmitLog("[Config] " + ShopsOpenAtNightText + note);
        }

        private string SecretItemRespawnDaysText => "SecretItemRespawnDays=" + Config.SecretItemRespawnDays +
            (Config.SecretItemRespawnDays > 0
                ? " (one-time/secret world spawns respawn after " + Config.SecretItemRespawnDays + " game day(s))"
                : " (off: vanilla permanent pickup)");

        private void ApplySecretItemRespawnDaysLocked(int days, out string note)
        {
            note = "";
            int clamped = Math.Max(0, Math.Min(ServerConfig.MaxSecretItemRespawnDays, days));
            if (Config.SecretItemRespawnDays == clamped)
                return;
            Config.SecretItemRespawnDays = clamped;
            note = SaveLiveRuleLocked(nameof(ServerConfig.SecretItemRespawnDays), clamped);
            if (clamped > 0)
                MigratePermanentForageToDays(clamped);
            EmitLog("[Config] " + SecretItemRespawnDaysText + note);
        }

        /// <summary>Saves one world rule changed while running. Returns a note for the operator when it was not saved.</summary>
        private string SaveLiveRuleLocked(string field, object value)
        {
            string note = "";
            string cfgPath = Config.ResolveSavePath(_worldDir);
            if (Config.AccessChangesSessionOnly)
            {
                note = " (this session only)";
            }
            else if (!_hasAccessConfig && string.IsNullOrWhiteSpace(Config.ConfigFilePath) &&
                !File.Exists(cfgPath) && !File.Exists(cfgPath + ".bak"))
            {
                // In-memory / ephemeral hosts must not materialize server.config.json on disk.
                note = " (session only: no persistent configuration)";
            }
            else if (!string.IsNullOrWhiteSpace(cfgPath))
            {
                try
                {
                    var map = ServerConfig.ReadFields(cfgPath, out var disk, out bool recovered, Config.CanonicalDedicatedGameplay);
                    RequireMatchingLiveAccessConfig(cfgPath, disk, map);
                    _hasAccessConfig = true;
                    map[field] = value;
                    ServerConfig.WriteFields(cfgPath, map, recovered, Config.CanonicalDedicatedGameplay);
                }
                catch (Exception ex) { note = " (live only; config save failed: " + ex.Message + ")"; }
            }
            return note;
        }

        internal bool TrySetEmbeddedWorldPaused(bool? paused, out bool effectivePaused)
        {
            effectivePaused = _paused;
            if (!CanPumpEmbeddedWorld || PreparingStop || RequiresStorageRecovery || Wal.HasOpenFrame)
                return false;
            Action publishEvent;
            bool next;
            lock (WalTx.SyncRoot)
            {
                if (!CanPumpEmbeddedWorld || PreparingStop || RequiresStorageRecovery || Wal.HasOpenFrame)
                {
                    effectivePaused = _paused;
                    return false;
                }
                next = paused ?? !_paused;
                publishEvent = ApplyWorldPausedChangeLocked(next);
                effectivePaused = _paused;
            }
            publishEvent?.Invoke();
            effectivePaused = _paused;
            return CanPumpEmbeddedWorld && !PreparingStop && !RequiresStorageRecovery && effectivePaused == next;
        }

        private Action ApplyWorldPausedChangeLocked(bool nextPaused)
        {
            if (nextPaused == _paused) return null;
            _paused = nextPaused;
            _pauseRevision++;
            PauseStateMsg pMsg = BuildPauseStateMsg();
            var targets = new List<uint>();
            foreach (var sess in _sessionsById.Values)
            {
                if (sess.Stage == PeerJoinStage.Playing)
                    targets.Add(sess.SessionId);
            }
            for (int i = 0; i < targets.Count; i++)
            {
                if (_sessionsById.TryGetValue(targets[i], out var sess) && sess.Stage == PeerJoinStage.Playing)
                    _transport.SendToPeer(sess.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, pMsg);
            }
            if (Events != null && Events.HasSubscribers<SailwindCoop.Server.Contracts.WorldPausedChangedEvent>())
            {
                bool pausedSnapshot = _paused;
                return () => Events.Publish(new SailwindCoop.Server.Contracts.WorldPausedChangedEvent
                {
                    IsPaused = pausedSnapshot,
                });
            }
            return null;
        }

        private string ExecuteCommittedAdminCommand(string commandLine, uint? callerSessionId, out Action postReplyAction)
        {
            postReplyAction = null;
#if HEADLESS_SERVER
            if (AdminLabFence.IsLab(Database) && !AdminLabHealth(force: true))
                return "LAB proof changed; shutting down the disposable world.";
#endif
            if (string.IsNullOrWhiteSpace(commandLine)) return "Empty command.";
            string[] parts = commandLine.Trim().Split(new[] { ' ' }, 2, StringSplitOptions.RemoveEmptyEntries);
            string cmd = parts[0].ToLowerInvariant();
            string arg = parts.Length > 1 ? parts[1].Trim() : "";
            if (RequiresStorageRecovery || Wal.HasOpenFrame)
            {
                if (cmd == "panel-snapshot" || (cmd == "status" && string.Equals(arg, "--json", StringComparison.OrdinalIgnoreCase)))
                    return SimpleJson.SerializeObject(BuildPanelStatusObject(null, 0, 0, null));
                return RequiresStorageRecovery ? "World storage recovery required: " + Wal.RecoveryFailure :
                    "World transaction in progress; no committed view is available.";
            }
            if (_finalDrainPhase != FinalDrainPhase.NotStarted && cmd != "status" && cmd != "players" &&
                cmd != "list" && cmd != "help" && cmd != "?")
                return "Final shutdown is already in progress.";

            switch (cmd)
            {
                case "help":
                case "?":
                {
                    string baseHelp = "Commands: status, reload-config, players (list), crew [list|create|join|leave|leader|treasury|assign-boat|rename-boat], save, pause [on|off], passout [boat|port], nightshops [on|off], secretrespawn [days|off], kick <netId|name>, reset-player <netId|name|playerId|pubKeyHex>, ban <netId|playerId>, unban <playerId>, bans, op <netId|playerId>, deop <id>, ops, whitelist [list|add|remove] [id], modapi [status|explain <guid>|prune <guid>], plugins" +
#if !THUNDERSTORE
                           ", reload-mods" +
#endif
                           ", drain, stop";
                    IReadOnlyList<AdminCommandRegistration> extraCmds = AdminCommands?.GetUniqueRegistrations();
                    if (extraCmds == null || extraCmds.Count == 0)
                        return baseHelp;
                    var sbHelp = new StringBuilder(baseHelp);
                    sbHelp.Append(" | Plugin commands: ");
                    for (int i = 0; i < extraCmds.Count; i++)
                    {
                        if (i > 0) sbHelp.Append(", ");
                        sbHelp.Append(SanitizeForLog(extraCmds[i].Name));
                    }
                    return sbHelp.ToString();
                }

                case "crew":
                    return ExecuteCrewAdminCommand(arg);

                case "debug":
                    return ExecuteDebugAdminCommand(arg, callerSessionId);

                case "modapi":
                {
                    string[] sub = string.IsNullOrWhiteSpace(arg)
                        ? Array.Empty<string>()
                        : arg.Split(new[] { ' ' }, 2, StringSplitOptions.RemoveEmptyEntries);
                    string action = sub.Length > 0 ? sub[0].ToLowerInvariant() : "status";
                    string param = sub.Length > 1 ? sub[1].Trim() : "";
                    if (action == "status")
                    {
                        return "ModApi: entries=" + (ModApi?.EntryCount ?? 0) +
                               " bytes=" + (ModApi?.TotalBytes ?? 0) +
                               " droppedRate=" + (ModRouter?.DroppedByRateLimitCount ?? 0) +
                               " droppedAuth=" + (ModRouter?.DroppedByAuthorityCount ?? 0) +
                               " rejectedStreams=" + (ModRouter?.RejectedStreamsCount ?? 0);
                    }
                    if (action == "explain") return ExplainModApi(param);
                    if (action == "release") return ReleaseModApi(param);
                    if (action == "prune")
                    {
                        if (string.IsNullOrWhiteSpace(param))
                            return "Usage: modapi prune <modGuid|0xModId>";
                        int removed = ModApi != null ? ModApi.PruneMod(param) : 0;
                        return "Pruned " + removed + " mod state entries for " + param + ".";
                    }
                    return "Usage: modapi [status|explain <modGuid>|release <modGuid>|prune <modGuid|0xModId>]";
                }

                case "plugins":
                {
                    var v4Guids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var lines = new List<string>();
                    for (int i = 0; i < _v4Plugins.Count; i++)
                    {
                        RegisteredV4Plugin v4 = _v4Plugins[i];
                        if (v4 == null || v4.Metadata == null) continue;
                        v4Guids.Add(v4.Metadata.Guid ?? "");
                        lines.Add("  " + SanitizeForLog(v4.Metadata.DisplayName) + " (" + SanitizeForLog(v4.Metadata.Guid) +
                            " v" + SanitizeForLog(v4.Metadata.Version) + ", api=v" + v4.Metadata.ApiVersion + ")" +
                            (v4.FaultGuard.Suspended ? " [SUSPENDED]" : " [ACTIVE]") +
                            " faults=" + v4.FaultGuard.TotalErrorCount);
                    }
                    ServerPluginRegistrationInfo[] infos = PluginHost != null ? PluginHost.GetPluginInfos() : Array.Empty<ServerPluginRegistrationInfo>();
                    for (int i = 0; i < infos.Length; i++)
                    {
                        ServerPluginRegistrationInfo p = infos[i];
                        if (v4Guids.Contains(p.PluginGuid ?? "")) continue;
                        lines.Add("  " + SanitizeForLog(p.DisplayName) + " (" + SanitizeForLog(p.PluginGuid) +
                            " v" + SanitizeForLog(p.Version) + ", api=v" + p.ApiVersion + ")" +
                            (p.Suspended ? " [SUSPENDED]" : " [ACTIVE]") +
                            " faults=" + p.ErrorCount);
                    }
                    if (lines.Count == 0)
                        return "No server plugins loaded.";
                    var sb = new StringBuilder();
                    sb.Append("Server plugins (" + lines.Count + "):");
                    for (int i = 0; i < lines.Count; i++)
                        sb.Append('\n').Append(lines[i]);
                    return sb.ToString();
                }

                case "players":
                case "list":
                {
                    var list = new List<WorldClientSession>(_sessionsByNetId.Values);
                    list.Sort((a, b) => a.NetId.CompareTo(b.NetId));
                    var pendingModList = new List<WorldClientSession>();
                    foreach (var s in _sessionsById.Values)
                    {
                        if (s.NetId == 0u && s.Stage == PeerJoinStage.CheckingMods)
                            pendingModList.Add(s);
                    }
                    pendingModList.Sort((a, b) => a.SessionId.CompareTo(b.SessionId));

                    int totalVisible = _sessionsByNetId.Count + pendingModList.Count;
                    var sb = new StringBuilder();
                    sb.Append("Players online: ").Append(PlayingCount).Append('/').Append(Config.EmbeddedCapacity);
                    if (totalVisible != PlayingCount)
                        sb.Append(" (").Append(totalVisible).Append(" connected)");
                    for (int i = 0; i < list.Count; i++)
                    {
                        WorldClientSession s = list[i];
                        sb.Append('\n')
                          .Append("  NetId=").Append(s.NetId)
                          .Append(" \"").Append(SanitizeForLog(s.PlayerName)).Append('"')
                          .Append(" [").Append(s.Stage).Append(']')
                          .Append(" Bubble=").Append(s.Routing.BubbleId)
                          .Append(s.Routing.IsBubbleLeader ? "*" : "");
                        if (s.AboardBoatIndex != 0)
                            sb.Append(" Boat=").Append(s.AboardBoatIndex);
                        sb.Append(" Ping=").Append(s.PingMs).Append("ms")
                          .Append(" PlayerId=").Append(s.PlayerId.ToString("N"));
                        if (s.UnknownMods?.Count > 0)
                            sb.Append(" Unknown mods: ").Append(string.Join(", ", s.UnknownMods.ToArray()));
                    }
                    for (int i = 0; i < pendingModList.Count; i++)
                    {
                        WorldClientSession s = pendingModList[i];
                        sb.Append('\n')
                          .Append("  Session=").Append(s.SessionId)
                          .Append(" \"").Append(SanitizeForLog(s.EffectivePlayerName)).Append('"')
                          .Append(" [").Append(s.Stage).Append(']')
                          .Append(" Ping=").Append(s.PingMs).Append("ms")
                          .Append(" PlayerId=").Append(s.EffectivePlayerId.ToString("N"));
                    }
                    return sb.ToString();
                }

                case "status":
                    if (string.Equals(arg, "--json", StringComparison.OrdinalIgnoreCase))
                        return SimpleJson.SerializeObject(BuildPanelStatusObject(
                            RequiresStorageRecovery ? "save_failed" : IsDraining ? "draining" : "running",
                            0, _clock.ElapsedMilliseconds / 1000L, ""));
                    if (RequiresStorageRecovery)
                        return "World storage recovery required: " + Wal.RecoveryFailure;
                    return "World=" + Database.WorldId +
                           " Tick=" + Database.ServerTick +
                           " Day=" + Database.GameDay +
                           " Peers=" + _sessionsById.Count +
                           " Playing=" + PlayingCount +
                           " Bubbles=" + Clusterer.CurrentBubbles.Count +
                           " OpId=" + Database.LastOperationId +
                           " Gen=" + Checkpoints.CurrentGeneration +
                           " Paused=" + _paused;

                case "panel-snapshot":
                    return SimpleJson.SerializeObject(BuildPanelStatusObject(_draining ? "draining" : "running", 0, _clock.ElapsedMilliseconds / 1000L, ""));

                case "reload-config":
#if !THUNDERSTORE
                case "reload-mods":
                case "reloadmods":
#endif
                {
                    string cfgPath = Config.ResolveSavePath(_worldDir);
                    if (!Config.AccessChangesSessionOnly && !string.IsNullOrWhiteSpace(cfgPath) &&
                        (File.Exists(cfgPath) || File.Exists(cfgPath + ".bak")))
                    {
                        if (ServerConfig.TryLoadReadOnlyFromFile(cfgPath, out ServerConfig diskCfg, out string loadErr,
                            Config.CanonicalDedicatedGameplay,
                            (disk, fields) => RequireMatchingLiveAccessConfig(cfgPath, disk, fields)) && diskCfg != null)
                        {
                            Config.RequiredModGuids = diskCfg.RequiredModGuids ?? new List<string>();
                            Config.ConfirmedNonItemMods = diskCfg.ConfirmedNonItemMods ?? new List<string>();
                            Config.ConfirmedNonItemModsProblem = diskCfg.ConfirmedNonItemModsProblem;
                            Config.PinFirstClientMods = diskCfg.PinFirstClientMods;
                            Config.UnknownModPolicy = diskCfg.UnknownModPolicy;
                            Config.UnknownModPolicyProblem = diskCfg.UnknownModPolicyProblem;
                            Config.ApprovedModGuids = diskCfg.ApprovedModGuids ?? new List<string>();
                            Config.OrphanedPrefabPolicy = diskCfg.OrphanedPrefabPolicy;
                            Config.OrphanedPrefabPolicyProblem = diskCfg.OrphanedPrefabPolicyProblem;
                            Config.AutoRequireSharedClientMods = diskCfg.AutoRequireSharedClientMods;
#if !THUNDERSTORE
                            Config.ShareMods = diskCfg.ShareMods;
                            Config.ClientModsDirectory = diskCfg.ClientModsDirectory ?? "";
#endif
                        }
                        else if (!string.IsNullOrEmpty(loadErr))
                        {
                            return loadErr;
                        }
                    }
#if !THUNDERSTORE
                    ModSharing?.AbortAllUploads(_transport);
                    ModSharing?.Invalidate();
#endif
                    ServerModCatalogSnapshot snap = ModSharing != null ? ModSharing.GetSnapshot(CurrentLogicMs()) : ServerModCatalogSnapshot.Empty;
                    if (_sessionsById.Count == 0) ModCompat.SyncRequiredSignalFlaresPin();
                    ConfigureWorldPrefabs(snap);
                    foreach (WorldClientSession sess in new List<WorldClientSession>(_sessionsById.Values))
                    {
                        if (sess.Stage == PeerJoinStage.CheckingMods)
                        {
                            // The outstanding offer describes the old requirements. Its decision must not admit anyone.
                            DisconnectJoinPeer(sess.SessionId, RejectReason.SessionLocked, "Server mod requirements changed. Reconnect to check them.");
                            OnPeerDisconnected(sess.SessionId, "mod-catalog-reloaded");
                        }
                    }
#if !THUNDERSTORE
                    int sharedCount = snap != null && snap.Entries != null ? snap.Entries.Length : 0;
                    int reqCount = Config.RequiredModGuids != null ? Config.RequiredModGuids.Count : 0;
                    return "Reloaded client mods: catalog=" + sharedCount + ", shareMods=" + Config.ShareMods + ", required=" + reqCount +
                        ", unknownMods=" + Config.UnknownModPolicy +
                        (Config.UnknownModPolicyProblem.Length > 0 ? ". " + Config.UnknownModPolicyProblem : "") +
                        (Config.AccessChangesSessionOnly ? " (using live settings; configuration belongs to a different world)" : "");
#else
                    return "Reloaded item mod requirements.";
#endif
                }

                case "save":
                    GenerationManifest m = WriteAndPruneCheckpoint();
                    return m == null
                        ? "Checkpoint unavailable: storage is stopped or disposed."
                        : "Saved checkpoint generation " + m.Generation + " at OpId=" + m.LastOperationId;

                case "pause":
                {
                    if (!WorldPauseCommand.TryGetIntent(arg, out bool? paused)) return WorldPauseCommand.Usage;
                    postReplyAction = ApplyWorldPausedChangeLocked(paused ?? !_paused);
                    return "Paused=" + _paused;
                }

                case "passout":
                {
                    string modeArg = (arg ?? "").Trim().ToLowerInvariant();
                    if (modeArg.Length == 0)
                        return "PassOutRecoverToPort=" + Config.PassOutRecoverToPort +
                            (Config.PassOutRecoverToPort ? " (port / vanilla)" : " (boat / wake in place)");
                    bool nextMode;
                    if (modeArg == "boat" || modeArg == "onboat" || modeArg == "off" || modeArg == "false")
                        nextMode = false;
                    else if (modeArg == "port" || modeArg == "dock" || modeArg == "vanilla" || modeArg == "on" || modeArg == "true")
                        nextMode = true;
                    else
                        return "Usage: passout [boat|port]";
                    ApplyPassOutModeChangeLocked(nextMode, out string note);
                    return "PassOutRecoverToPort=" + Config.PassOutRecoverToPort +
                        (Config.PassOutRecoverToPort ? " (port / vanilla)" : " (boat / wake in place)") + note;
                }

                case "nightshops":
                {
                    string modeArg = (arg ?? "").Trim().ToLowerInvariant();
                    if (modeArg.Length == 0) return ShopsOpenAtNightText;
                    bool open = modeArg == "on" || modeArg == "open" || modeArg == "true";
                    if (!open && modeArg != "off" && modeArg != "closed" && modeArg != "false")
                        return "Usage: nightshops [on|off]";
                    ApplyShopsOpenAtNightLocked(open, out string note);
                    return ShopsOpenAtNightText + note;
                }

                case "secretrespawn":
                {
                    string modeArg = (arg ?? "").Trim().ToLowerInvariant();
                    if (modeArg.Length == 0) return SecretItemRespawnDaysText;
                    int nextDays;
                    if (modeArg == "off" || modeArg == "never" || modeArg == "vanilla")
                        nextDays = 0;
                    else if (!int.TryParse(modeArg, NumberStyles.Integer, CultureInfo.InvariantCulture, out nextDays) ||
                        nextDays < 0 || nextDays > ServerConfig.MaxSecretItemRespawnDays)
                        return "Usage: secretrespawn [0.." + ServerConfig.MaxSecretItemRespawnDays + "|off]";
                    ApplySecretItemRespawnDaysLocked(nextDays, out string note);
                    return SecretItemRespawnDaysText + note;
                }

                case "kick":
                {
                    string targetArg = UnwrapQuotes(arg);
                    if (string.IsNullOrWhiteSpace(targetArg))
                        return "Usage: kick <netId|playerName|playerId>";
                    if (uint.TryParse(targetArg, out uint kickNetId) && _sessionsByNetId.TryGetValue(kickNetId, out WorldClientSession kSess))
                    {
                        _transport.DisconnectPeer(kSess.SessionId, RejectReason.SessionLocked, "Kicked by operator.");
                        OnAdminPeerDisconnected(kSess.SessionId, "admin-kick");
                        return "Kicked NetId " + kickNetId;
                    }
                    if (IdentityStore.TryNormalizePersistentIdentifier(targetArg, out string normKickId) &&
                        (Guid.TryParse(normKickId, out Guid kickPid) || IdentityStore.TryDerivePlayerIdFromHexKey(normKickId, out kickPid)) &&
                        kickPid != Guid.Empty)
                    {
                        var pidSessions = new List<WorldClientSession>();
                        foreach (var sess in _sessionsById.Values)
                        {
                            if (sess.Stage != PeerJoinStage.Connected && sess.EffectivePlayerId == kickPid)
                                pidSessions.Add(sess);
                        }
                        if (pidSessions.Count > 0)
                        {
                            for (int i = 0; i < pidSessions.Count; i++)
                            {
                                _transport.DisconnectPeer(pidSessions[i].SessionId, RejectReason.SessionLocked, "Kicked by operator.");
                                OnAdminPeerDisconnected(pidSessions[i].SessionId, "admin-kick");
                            }
                            return "Kicked PlayerId " + kickPid.ToString("N");
                        }
                    }
                    var nameMatches = new List<WorldClientSession>();
                    foreach (var sess in _sessionsById.Values)
                    {
                        if (sess.Stage != PeerJoinStage.Connected &&
                            !string.IsNullOrEmpty(sess.EffectivePlayerName) &&
                            string.Equals(sess.EffectivePlayerName, targetArg, StringComparison.OrdinalIgnoreCase))
                        {
                            nameMatches.Add(sess);
                        }
                    }
                    if (nameMatches.Count == 1)
                    {
                        WorldClientSession target = nameMatches[0];
                        string targetName = SanitizeForLog(target.EffectivePlayerName);
                        uint targetNetId = target.NetId;
                        _transport.DisconnectPeer(target.SessionId, RejectReason.SessionLocked, "Kicked by operator.");
                        OnAdminPeerDisconnected(target.SessionId, "admin-kick");
                        return targetNetId != 0u
                            ? ("Kicked NetId " + targetNetId + " (\"" + targetName + "\")")
                            : ("Kicked \"" + targetName + "\"");
                    }
                    if (nameMatches.Count > 1)
                        return "Multiple players match \"" + SanitizeForLog(targetArg) + "\"; use kick <netId|playerId>.";
                    return "Unknown NetId or player name.";
                }

                case "reset-player":
                case "resetplayer":
                {
                    if (string.IsNullOrWhiteSpace(arg))
                        return "Usage: reset-player <netId|playerName|playerId|pubKeyHex>";
                    if (!TryResolveTargetIdentifier(arg, out string resolvedId, out string idErr))
                        return idErr;
                    if ((!Guid.TryParse(resolvedId, out Guid targetPid) &&
                         !IdentityStore.TryDerivePlayerIdFromHexKey(resolvedId, out targetPid)) ||
                        targetPid == Guid.Empty)
                        return "Could not resolve target PlayerId.";
                    using var historyScope = History?.BeginAdminScope(Database);
                    // Pre-validate before disconnecting any online session or stripping crew invites.
                    var toKick = new List<uint>();
                    foreach (var sess in _sessionsById.Values)
                    {
                        if (sess.EffectivePlayerId != targetPid) continue;
                        if (targetPid == EmbeddedOwnerPlayerId)
                            return "Stop the embedded server or use New Bubble World before resetting the active host player.";
                        toKick.Add(sess.SessionId);
                    }
                    bool BoatInUse(ushort boat)
                    {
                        // Disconnecting the target may start a handover. PurgeMissingVessels cancels it after commit.
                        if (Dice.HasTableOn(boat)) return true;
                        foreach (var session in _sessionsById.Values)
                            if (session.EffectivePlayerId != targetPid && session.AboardBoatIndex == boat) return true;
                        return false;
                    }
                    if (!Economy.CanResetPlayer(targetPid, BoatInUse, out string preResetErr))
                        return preResetErr;

                    var deferredDisconnects = new List<uint>();
                    for (int i = 0; i < toKick.Count; i++)
                    {
                        uint kickSid = toKick[i];
                        if (callerSessionId.HasValue && callerSessionId.Value == kickSid)
                            deferredDisconnects.Add(kickSid);
                        else
                            _transport.DisconnectPeer(kickSid, RejectReason.SessionLocked,
                                "Character reset by admin; reconnect to choose a new starting location.");
                        OnAdminPeerDisconnected(kickSid, "admin-reset-player");
                    }
                    if (deferredDisconnects.Count > 0)
                    {
                        long disconnectAtMs = CurrentLogicMs() + 120L;
                        postReplyAction = () =>
                        {
                            for (int i = 0; i < deferredDisconnects.Count; i++)
                            {
                                _scheduledDisconnects.Add(new ScheduledPeerDisconnect
                                {
                                    SessionId = deferredDisconnects[i],
                                    ExecuteAtMs = disconnectAtMs,
                                    Reason = RejectReason.SessionLocked,
                                    Detail = "Character reset by admin; reconnect to choose a new starting location.",
                                });
                            }
                        };
                    }
                    if (toKick.Count > 0)
                        StepClustering(CurrentLogicMs(), forceRun: true);

                    int housesBeforeReset = Database.OwnedHouses.Count;
                    Database.Sidecars.TryGetValue("cargo.v1.credit", out byte[] preResetCreditBlob);
                    var preResetVessels = new List<VesselRecord>(Database.Vessels.Count);
                    foreach (VesselRecord curVr in Database.Vessels.Values)
                    {
                        if (curVr != null)
                            preResetVessels.Add(curVr);
                    }
                    var preResetAllItemIds = new List<uint>(Database.Items.Count);
                    var preResetWorldItemIds = new List<uint>();
                    var preResetOwnedItemIds = new List<uint>();
                    foreach (ItemRecord curIr in Database.Items.Values)
                    {
                        if (curIr == null || curIr.Placement == ItemPlacementKind.Tombstone)
                            continue;
                        preResetAllItemIds.Add(curIr.ItemId);
                        if (curIr.Placement != ItemPlacementKind.PlayerBelt)
                            preResetWorldItemIds.Add(curIr.ItemId);
                        if (curIr.OwnerPlayerId == targetPid)
                            preResetOwnedItemIds.Add(curIr.ItemId);
                    }
                    bool resetOk = Economy.ResetPlayer(
                        targetPid,
                        BoatInUse,
                        DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                        out string summary,
                        out string resetErr);
                    if (!resetOk)
                    {
                        postReplyAction = null;
                        return toKick.Count > 0 ? ("Disconnected active session; " + resetErr) : resetErr;
                    }

                    PrunePlayerCrewInvites(targetPid);

                    var deletedResetVessels = new List<VesselRecord>();
                    for (int vi = 0; vi < preResetVessels.Count; vi++)
                    {
                        VesselRecord oldV = preResetVessels[vi];
                        if (!Database.Vessels.ContainsKey(oldV.VesselId))
                        {
                            deletedResetVessels.Add(oldV);
                            InvalidateRefitLeasesForBoat(oldV.BoatIndex);
                            ResetVesselPoseHead(oldV.BoatIndex);
                        }
                    }

                    var deletedResetItemIds = new List<uint>();
                    for (int idx = 0; idx < preResetAllItemIds.Count; idx++)
                    {
                        uint iid = preResetAllItemIds[idx];
                        if (!Database.Items.TryGetValue(iid, out ItemRecord curItem) ||
                            curItem == null ||
                            curItem.Placement == ItemPlacementKind.Tombstone)
                        {
                            deletedResetItemIds.Add(iid);
                            _liveMissionCargoItemIds.Remove(iid);
                        }
                    }

                    PruneOrphanedRefitLeases();
                    Handovers.PurgeMissingVessels(Database);
                    var modDeleteDeltas = ModApi != null ? new List<ModStateDeltaEntry>() : null;
                    if (ModApi != null)
                        ModApi.PruneOrphanedState(Database, modDeleteDeltas);
                    if (ModCompat != null)
                    {
                        var compatPeers = BuildActiveModCompatPeers();
                        if (deletedResetVessels.Count > 0)
                        {
                            for (int vi = 0; vi < deletedResetVessels.Count; vi++)
                            {
                                VesselRecord delVr = deletedResetVessels[vi];
                                ModCompat.PruneDeletedEntities(
                                    delVr.BoatIndex,
                                    vi == 0 ? deletedResetItemIds : null,
                                    delVr.VesselId,
                                    vi == 0 ? targetPid : Guid.Empty,
                                    _transport,
                                    compatPeers);
                            }
                        }
                        else
                        {
                            ModCompat.PruneDeletedEntities(0, deletedResetItemIds, Guid.Empty, targetPid, _transport, compatPeers);
                        }
                    }

                    StepClustering(CurrentLogicMs(), forceRun: true);
                    if (_sessionsById.Count > 0)
                    {
                        for (int idx = 0; idx < preResetOwnedItemIds.Count; idx++)
                        {
                            uint iid = preResetOwnedItemIds[idx];
                            if (Database.Items.TryGetValue(iid, out ItemRecord survivingOwned) &&
                                survivingOwned != null &&
                                survivingOwned.Placement != ItemPlacementKind.Tombstone &&
                                survivingOwned.OwnerPlayerId == Guid.Empty)
                            {
                                PublishOwnership(survivingOwned);
                            }
                        }

                        Database.Sidecars.TryGetValue("cargo.v1.credit", out byte[] postResetCreditBlob);
                        if (!ReferenceEquals(preResetCreditBlob, postResetCreditBlob))
                        {
                            var creditView = CargoCreditView();
                            foreach (var peer in _sessionsById.Values)
                            {
                                if (peer.Stage == PeerJoinStage.Playing || peer.Stage == PeerJoinStage.WaitingCatchUpAck)
                                    SendCargoReply(peer, creditView);
                            }
                        }
                    }
                    for (int idx = 0; idx < preResetWorldItemIds.Count; idx++)
                    {
                        uint iid = preResetWorldItemIds[idx];
                        if (Database.Items.TryGetValue(iid, out ItemRecord curItem) &&
                            curItem != null &&
                            curItem.Placement != ItemPlacementKind.Tombstone)
                            continue;
                        var dso = new DespawnObjectMsg
                        {
                            Kind = (byte)NetObjKind.Item,
                            InstanceId = unchecked((int)iid),
                        };
                        var resetItemRecipients = new List<WorldClientSession>(_sessionsById.Values);
                        for (int ri = 0; ri < resetItemRecipients.Count; ri++)
                        {
                            WorldClientSession playingSess = resetItemRecipients[ri];
                            if (playingSess.Stage == PeerJoinStage.Playing ||
                                playingSess.Stage == PeerJoinStage.WaitingCatchUpAck)
                                _transport.SendToPeer(playingSess.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, dso);
                            else if (playingSess.Stage == PeerJoinStage.LoadingBootstrap)
                                EnqueueCatchUp(playingSess, PeerExt.InteractiveChannel, dso);
                        }
                    }
                    for (int vi = 0; vi < deletedResetVessels.Count; vi++)
                    {
                        VesselRecord delVr = deletedResetVessels[vi];
                        if (delVr.BoatIndex == 0)
                            continue;
                        var removedMsg = new VesselLifecycleStateMsg
                        {
                            Kind = VesselLifecycleStateMsg.KindRemovedSoldVessel,
                            Succeeded = true,
                            BoatIndex = delVr.BoatIndex,
                            VesselId = delVr.VesselId,
                            OwnerCrewId = delVr.OwnerCrewId,
                            ErrorReason = "reset",
                        };
                        var resetVesselRecipients = new List<WorldClientSession>(_sessionsById.Values);
                        for (int ri = 0; ri < resetVesselRecipients.Count; ri++)
                        {
                            WorldClientSession playingSess = resetVesselRecipients[ri];
                            if (playingSess.Stage == PeerJoinStage.Playing ||
                                playingSess.Stage == PeerJoinStage.WaitingCatchUpAck)
                                _transport.SendToPeer(playingSess.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, removedMsg);
                            else if (playingSess.Stage == PeerJoinStage.LoadingBootstrap)
                                EnqueueCatchUp(playingSess, PeerExt.InteractiveChannel, removedMsg);
                        }
                    }
                    if (modDeleteDeltas != null && modDeleteDeltas.Count > 0)
                        BroadcastModDeltas(1u, modDeleteDeltas);
                    BroadcastCrewRosterToAllPlaying();
                    if (Database.OwnedHouses.Count != housesBeforeReset)
                        BroadcastHouseOwnershipSyncToAll(requestId: 0u, requesterSessionId: 0u);
                    return summary;
                }

                case "ban":
                {
                    if (!TryResolveTargetIdentifier(arg, out string banId, out string err))
                        return string.IsNullOrWhiteSpace(arg) ? "Usage: ban <netId|playerId|pubKeyHex>" : err;
                    if (!TryCommitAccessChange(nameof(ServerConfig.BlacklistIds), banId, true, out _, out string note))
                        return note;
                    var toKick = new List<uint>();
                    foreach (var sess in _sessionsById.Values)
                    {
                        if (Identity.IsBanned(sess.EffectivePlayerId, sess.EffectivePubKeyHex))
                            toKick.Add(sess.SessionId);
                    }
                    for (int i = 0; i < toKick.Count; i++)
                    {
                        _transport.DisconnectPeer(toKick[i], RejectReason.SessionLocked, "Banned by operator.");
                        OnAdminPeerDisconnected(toKick[i], "admin-ban");
                    }
                    return "Banned identifier " + banId + note;
                }

                case "unban":
                case "pardon":
                {
                    if (string.IsNullOrWhiteSpace(arg))
                        return "Usage: unban <playerId|pubKeyHex>";
                    string lookup = arg.Trim();
                    string err = "";
                    bool resolved = IdentityStore.TryNormalizePersistentIdentifier(lookup, out string norm) ||
                                    TryResolveTargetIdentifier(lookup, out norm, out err);
                    if (!resolved)
                        norm = lookup;
                    if (!TryCommitAccessChange(nameof(ServerConfig.BlacklistIds), norm, false, out bool changed, out string note))
                        return note;
                    if (changed)
                        return "Unbanned identifier " + SanitizeForLog(norm, 80) + note;
                    return resolved
                        ? ("Identifier not found in ban list: " + norm)
                        : err;
                }

                case "bans":
                case "banlist":
                    return (Config.BlacklistIds == null || Config.BlacklistIds.Count == 0)
                        ? "Ban list is empty."
                        : ("Banned (" + Config.BlacklistIds.Count + "): " + string.Join(", ", Config.BlacklistIds));

                case "op":
                {
                    if (!TryResolveTargetIdentifier(arg, out string opId, out string err))
                        return string.IsNullOrWhiteSpace(arg) ? "Usage: op <netId|playerId|pubKeyHex>" : err;
                    if (!TryCommitAccessChange(nameof(ServerConfig.AdminIds), opId, true, out _, out string note))
                        return note;
                    BroadcastCrewRosterToAllPlaying();
                    return "Granted admin to " + opId + note;
                }

                case "deop":
                {
                    string lookup = UnwrapQuotes(arg);
                    if (string.IsNullOrWhiteSpace(lookup))
                        return "Usage: deop <netId|playerId|pubKeyHex>";
                    bool resolved = TryResolveTargetIdentifier(lookup, out string deopId, out string err);
                    if (!resolved)
                        deopId = lookup;
                    if (!TryCommitAccessChange(nameof(ServerConfig.AdminIds), deopId, false, out bool changed, out string note))
                        return note;
                    if (changed)
                    {
                        BroadcastCrewRosterToAllPlaying();
                        return "Revoked admin from " + SanitizeForLog(deopId, 80) + note;
                    }
                    return resolved
                        ? ("Admin not found: " + deopId)
                        : err;
                }

                case "ops":
                case "admins":
                    return (Config.AdminIds == null || Config.AdminIds.Count == 0)
                        ? "Admin list is empty."
                        : ("Admins (" + Config.AdminIds.Count + "): " + string.Join(", ", Config.AdminIds));

                case "whitelist":
                {
                    string[] sub = string.IsNullOrWhiteSpace(arg)
                        ? Array.Empty<string>()
                        : arg.Split(new[] { ' ' }, 2, StringSplitOptions.RemoveEmptyEntries);
                    string action = sub.Length > 0 ? sub[0].ToLowerInvariant() : "list";
                    string target = sub.Length > 1 ? sub[1].Trim() : "";
                    if (action == "list")
                    {
                        return (Config.WhitelistIds == null || Config.WhitelistIds.Count == 0)
                            ? "Whitelist is empty (all players allowed)."
                            : ("Whitelist (" + Config.WhitelistIds.Count + "): " + string.Join(", ", Config.WhitelistIds));
                    }
                    if (action == "add")
                    {
                        if (!TryResolveTargetIdentifier(target, out string wlId, out string err))
                            return string.IsNullOrWhiteSpace(target) ? "Usage: whitelist add <netId|playerId|pubKeyHex>" : err;
                        if (!TryCommitAccessChange(nameof(ServerConfig.WhitelistIds), wlId, true, out _, out string note))
                            return note;
                        DisconnectNonWhitelistedPeers();
                        return "Added to whitelist: " + wlId + note;
                    }
                    if (action == "remove")
                    {
                        string removeTarget = UnwrapQuotes(target);
                        if (string.IsNullOrWhiteSpace(removeTarget))
                            return "Usage: whitelist remove <netId|playerId|pubKeyHex>";
                        bool resolved = TryResolveTargetIdentifier(removeTarget, out string wlRemoveId, out string err);
                        if (!resolved)
                            wlRemoveId = removeTarget;
                        if (!TryCommitAccessChange(nameof(ServerConfig.WhitelistIds), wlRemoveId, false, out bool changed, out string note))
                            return note;
                        if (changed)
                        {
                            DisconnectNonWhitelistedPeers();
                            return "Removed from whitelist: " + SanitizeForLog(wlRemoveId, 80) + note;
                        }
                        return resolved
                            ? ("Not in whitelist: " + wlRemoveId)
                            : err;
                    }
                    return "Usage: whitelist [list|add <netId|playerId>|remove <netId|playerId>]";
                }

                case "drain":
                    if (string.IsNullOrEmpty(arg) ||
                        string.Equals(arg, "on", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(arg, "true", StringComparison.OrdinalIgnoreCase))
                    {
                        _draining = true;
                        DisconnectPendingHandshakeSessionsForDrain();
                        return "Draining server; new joins disabled.";
                    }
                    if (string.Equals(arg, "off", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(arg, "false", StringComparison.OrdinalIgnoreCase))
                    {
                        _draining = false;
                        return "Drain cancelled; new joins enabled.";
                    }
                    return "Usage: drain [on|off]";

                case "stop":
                    _draining = true;
                    DisconnectPendingHandshakeSessionsForDrain();
                    return "Draining server; new joins disabled (use server console 'stop' or SIGTERM to exit process).";

                default:
                    if (AdminCommands != null && AdminCommands.TryExecuteRegistered(cmd, arg, out string registeredReply))
                        return registeredReply ?? "";
                    if (PluginHost != null && PluginHost.PluginCount > 0)
                    {
                        var cmdCtx = new AdminCommandContext
                        {
                            CommandLine = commandLine,
                            Command = cmd,
                            Arguments = arg,
                        };
                        if (PluginHost.TryHandleAdminCommand(cmdCtx))
                            return cmdCtx.Reply ?? "";
                    }
                    return "Unknown command: " + cmd + " (type 'help' for commands)";
            }
        }

        public void PollNetwork()
        {
            if (_disposed || RequiresStorageRecovery || _finalDrainPhase != FinalDrainPhase.NotStarted) return;
            if (_transport is LiteNetLibWorldTransport liteNet)
                liteNet.PollEvents();
        }

        private void FlushScheduledDisconnects(long nowMs)
        {
            if (_scheduledDisconnects.Count == 0) return;
            for (int i = _scheduledDisconnects.Count - 1; i >= 0; i--)
            {
                ScheduledPeerDisconnect d = _scheduledDisconnects[i];
                if (nowMs >= d.ExecuteAtMs)
                {
                    _scheduledDisconnects.RemoveAt(i);
                    _transport.DisconnectPeer(d.SessionId, d.Reason, d.Detail);
                }
            }
        }

        private void AdvanceDiceTables(long nowMs)
        {
            long wallNowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            List<AdvancedDiceTable> advanced = Dice.AdvanceTables(nowMs, wallNowMs);
            if (advanced == null) return;
            for (int i = 0; i < advanced.Count; i++)
            {
                AdvancedDiceTable entry = advanced[i];
                BroadcastDiceTableState(entry.BubbleId, entry.TableId, syncSeatedWallets: entry.Completed, sendBaseline: entry.Removed);
                if (entry.Removed)
                    Dice.PurgeIfRemoved(entry.TableId);
            }
        }

        private string ExecuteCrewAdminCommand(string arg)
        {
            long wallNowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            string[] args = SplitQuotedTokens(arg);
            string sub = args.Length > 0 ? args[0].ToLowerInvariant() : "list";

            if (sub == "list")
            {
                var sb = new StringBuilder();
                sb.Append("Crews (mode=").Append(Config.NormalizedCrewMode)
                  .Append(", total=").Append(Database.Crews.Count).Append("):");
                var crews = new List<CrewRecord>(Database.Crews.Values);
                crews.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
                for (int i = 0; i < crews.Count; i++)
                {
                    CrewRecord c = crews[i];
                    string leaderName = c.LeaderPlayerId != Guid.Empty && Database.Players.TryGetValue(c.LeaderPlayerId, out PlayerRecord lpr)
                        ? SanitizeForLog(lpr.Name)
                        : "-";
                    sb.Append('\n')
                      .Append("  [").Append(c.CrewId.ToString("N").Substring(0, 8)).Append("] ")
                      .Append('"').Append(SanitizeForLog(c.Name)).Append('"')
                      .Append(c.IsGlobalSingleCrew ? " (global)" : (!c.IsExplicitTeam && c.MemberPlayerIds.Count <= 1 ? " (solo)" : " (team)"))
                      .Append(" members=").Append(c.MemberPlayerIds.Count)
                      .Append(" boats=").Append(c.OwnedVesselIds.Count)
                      .Append(" sharedTreasury=").Append(c.UseSharedTreasury)
                      .Append(" treasury=[").Append(string.Join(",", c.Treasury ?? new int[4])).Append(']')
                      .Append(" leader=").Append(leaderName);
                }
                return sb.ToString();
            }

            // The console changes the same ownership rows as ordinary player crew actions.
            // Observe earlier player changes first; never suppress the gameplay route itself.
            using var historyScope = History?.BeginAdminScope(Database);
            if (sub == "rename-boat" || sub == "rename_boat")
            {
                if (args.Length < 3)
                    return "Usage: crew rename-boat <boatIndex|vesselId> <newName|clear>";
                string targetTok = UnwrapQuotes(args[1]);
                Guid vGuid = Guid.Empty;
                if (!ushort.TryParse(targetTok, NumberStyles.Integer, CultureInfo.InvariantCulture, out ushort bIdx) || bIdx == 0)
                {
                    if (!Guid.TryParse(targetTok, out vGuid) || vGuid == Guid.Empty)
                        return "Usage: crew rename-boat <boatIndex|vesselId> <newName|clear>";
                }
                string rawBoatName = string.Join(" ", args, 2, args.Length - 2);
                if (string.Equals(rawBoatName.Trim(), "clear", StringComparison.OrdinalIgnoreCase))
                    rawBoatName = "";
                if (!Economy.RenameCrewVessel(Guid.Empty, vGuid, bIdx, rawBoatName, bypassAuth: true, wallNowMs, out VesselRecord renamedVr, out string err))
                    return err;
                BroadcastCrewRosterToAllPlaying();
                return string.IsNullOrEmpty(renamedVr.CustomName)
                    ? ("Cleared custom name on vessel #" + renamedVr.BoatIndex + " (" + (VesselCatalog ?? VesselCatalogService.Default).DescribeHull(renamedVr.PrefabIndex) + ").")
                    : ("Renamed vessel #" + renamedVr.BoatIndex + " to \"" + SanitizeForLog(renamedVr.CustomName, VesselManifestDto.MaxCustomNameChars) + "\".");
            }

            if (Config.IsSingleCrewMode)
                return "Crew mutations are disabled in single_crew mode.";

            if (sub == "create")
            {
                if (args.Length < 2) return "Usage: crew create <leaderIdOrName> [crewName] [on|off]";
                if (!TryResolvePlayerRecord(args[1], out PlayerRecord leader, out string pErr))
                    return pErr;
                string rawName = args.Length >= 3 ? (args[2] ?? "").Trim() : "";
                string crewName = rawName.Length > 0 ? rawName : (leader.Name + "'s Crew");
                if (crewName.Length > 40) crewName = crewName.Substring(0, 40);
                bool shared = Database.Crews.TryGetValue(leader.CrewId, out CrewRecord existingCrew) && existingCrew.UseSharedTreasury;
                if (args.Length >= 4)
                {
                    if (string.Equals(args[3], "on", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(args[3], "true", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(args[3], "1", StringComparison.Ordinal))
                        shared = true;
                    else if (string.Equals(args[3], "off", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(args[3], "false", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(args[3], "0", StringComparison.Ordinal))
                        shared = false;
                    else
                        return "Usage: crew create <leaderIdOrName> [crewName] [on|off]";
                }
                if (!Economy.CreateOrRenameCrew(leader.PlayerId, crewName, shared, wallNowMs, out string err))
                    return err;
                BroadcastWalletStateToCrew(leader.PlayerId);
                BroadcastCrewRosterToAllPlaying();
                return "Crew \"" + SanitizeForLog(crewName) + "\" updated for " + SanitizeForLog(leader.Name) + ".";
            }

            if (sub == "join")
            {
                if (args.Length < 3) return "Usage: crew join <playerIdOrName> <crewIdOrName>";
                if (!TryResolvePlayerRecord(args[1], out PlayerRecord pr, out string pErr))
                    return pErr;
                if (!TryResolveCrewRecord(args[2], out CrewRecord targetCrew, out string cErr))
                    return cErr;
                Guid prevCrew = pr.CrewId;
                if (!Economy.JoinCrew(pr.PlayerId, targetCrew.CrewId, wallNowMs, out string err))
                    return err;
                FlushPendingCargoChanges();
                BroadcastWalletStateToCrew(pr.PlayerId);
                BroadcastCrewRosterToAllPlaying();
                if (_rosterDue)
                {
                    SendCrewRosterNowToCrew(targetCrew.CrewId);
                    if (prevCrew != Guid.Empty && prevCrew != targetCrew.CrewId)
                        SendCrewRosterNowToCrew(prevCrew);
                }
                BroadcastCrewMissions(targetCrew.CrewId, 0u, false, 0, 0, 0, 0, false);
                if (prevCrew != Guid.Empty && prevCrew != targetCrew.CrewId)
                    BroadcastCrewMissions(prevCrew, 0u, false, 0, 0, 0, 0, false);
                if (Database.OwnedHouses.Count > 0)
                    BroadcastHouseOwnershipSyncToAll(requestId: 0u, requesterSessionId: 0u);
                return "Moved " + SanitizeForLog(pr.Name) + " to crew \"" + SanitizeForLog(targetCrew.Name) + "\".";
            }

            if (sub == "leave" || sub == "kick")
            {
                if (args.Length < 2) return "Usage: crew leave <playerIdOrName>";
                if (!TryResolvePlayerRecord(args[1], out PlayerRecord pr, out string pErr))
                    return pErr;
                Guid prevCrew = pr.CrewId;
                if (!Economy.LeaveCrewToSolo(Guid.Empty, pr.PlayerId, bypassLeaderCheck: true, wallNowMs, out string err))
                    return err;
                FlushPendingCargoChanges();
                if (_onlineSessionByPlayerId.TryGetValue(pr.PlayerId, out uint pSessId) &&
                    _sessionsById.TryGetValue(pSessId, out WorldClientSession pSess) &&
                    pSess.Stage == PeerJoinStage.Playing)
                {
                    SendPersonalWalletSnapshot(pSess);
                    SendCrewRosterToSession(pSess);
                    SendCrewMissionsToSession(pSess);
                }
                if (prevCrew != Guid.Empty) BroadcastWalletStateForCrewId(prevCrew);
                BroadcastCrewRosterToAllPlaying();
                if (Database.OwnedHouses.Count > 0)
                    BroadcastHouseOwnershipSyncToAll(requestId: 0u, requesterSessionId: 0u);
                return "Moved " + SanitizeForLog(pr.Name) + " to an independent solo crew.";
            }

            if (sub == "leader")
            {
                if (args.Length < 2) return "Usage: crew leader <playerIdOrName>";
                if (!TryResolvePlayerRecord(args[1], out PlayerRecord pr, out string pErr))
                    return pErr;
                if (!Economy.PromoteCrewLeader(Guid.Empty, pr.PlayerId, bypassLeaderCheck: true, wallNowMs, out string err))
                    return err;
                BroadcastCrewRosterToAllPlaying();
                return SanitizeForLog(pr.Name) + " is now crew leader.";
            }

            if (sub == "treasury")
            {
                if (args.Length < 3) return "Usage: crew treasury <crewIdOrName> <on|off>";
                if (!TryResolveCrewRecord(args[1], out CrewRecord crew, out string cErr))
                    return cErr;
                bool enable = string.Equals(args[2], "on", StringComparison.OrdinalIgnoreCase) ||
                              string.Equals(args[2], "true", StringComparison.OrdinalIgnoreCase) ||
                              string.Equals(args[2], "1", StringComparison.Ordinal);
                if (!Economy.SetCrewSharedTreasury(Guid.Empty, crew.CrewId, enable, bypassLeaderCheck: true, wallNowMs, out string err))
                    return err;
                BroadcastWalletStateForCrewId(crew.CrewId);
                BroadcastCrewRosterToAllPlaying();
                return "Shared treasury " + (enable ? "enabled" : "disabled") + " for crew \"" + SanitizeForLog(crew.Name) + "\".";
            }

            if (sub == "assign-boat")
            {
                if (args.Length < 3 || !ushort.TryParse(args[1], out ushort boatIdx))
                    return "Usage: crew assign-boat <boatIndex> <crewIdOrName|none>";
                Guid targetCrewId = Guid.Empty;
                string targetName = "Unowned";
                if (!string.Equals(args[2], "none", StringComparison.OrdinalIgnoreCase))
                {
                    if (!TryResolveCrewRecord(args[2], out CrewRecord crew, out string cErr))
                        return cErr;
                    targetCrewId = crew.CrewId;
                    targetName = SanitizeForLog(crew.Name);
                }
                if (!Economy.AssignVesselToCrew(boatIdx, targetCrewId, wallNowMs, out string err))
                    return err;
                InvalidateRefitLeasesForBoat(boatIdx);
                BroadcastCrewRosterToAllPlaying();
                return "Assigned vessel #" + boatIdx + " to " + targetName + ".";
            }

            return "Usage: crew [list|create|join|leave|leader|treasury|assign-boat|rename-boat]";
        }

        private bool TryResolvePlayerRecord(string raw, out PlayerRecord player, out string error)
        {
            player = null;
            error = null;
            string token = UnwrapQuotes(raw);
            if (string.IsNullOrWhiteSpace(token))
            {
                error = "Missing player identifier.";
                return false;
            }
            if (uint.TryParse(token, out uint netId) &&
                _sessionsByNetId.TryGetValue(netId, out WorldClientSession netSess) &&
                Database.Players.TryGetValue(netSess.PlayerId, out player))
            {
                return true;
            }
            if (Guid.TryParse(token, out Guid pid) && Database.Players.TryGetValue(pid, out player))
                return true;

            if (IdentityStore.TryDerivePlayerIdFromHexKey(token, out Guid pubKeyPid) &&
                Database.Players.TryGetValue(pubKeyPid, out player))
            {
                return true;
            }

            var exactMatches = new List<PlayerRecord>();
            var prefixMatches = new List<PlayerRecord>();
            foreach (var p in Database.Players.Values)
            {
                if (p == null) continue;
                if (string.Equals(p.Name, token, StringComparison.OrdinalIgnoreCase))
                    exactMatches.Add(p);
                else if (p.PlayerId.ToString("N").StartsWith(token, StringComparison.OrdinalIgnoreCase))
                    prefixMatches.Add(p);
            }
            if (exactMatches.Count == 1) { player = exactMatches[0]; return true; }
            if (exactMatches.Count > 1)
            {
                error = "Multiple players share name \"" + SanitizeForLog(token) + "\"; specify NetId or PlayerId.";
                return false;
            }
            if (prefixMatches.Count == 1) { player = prefixMatches[0]; return true; }
            if (prefixMatches.Count > 1)
            {
                error = "Ambiguous PlayerId prefix \"" + SanitizeForLog(token) + "\".";
                return false;
            }
            error = "Player not found: " + SanitizeForLog(token);
            return false;
        }

        private bool TryResolveCrewRecord(string raw, out CrewRecord crew, out string error)
        {
            crew = null;
            error = null;
            string token = UnwrapQuotes(raw);
            if (string.IsNullOrWhiteSpace(token))
            {
                error = "Missing crew identifier.";
                return false;
            }
            if (Guid.TryParse(token, out Guid cid) && Database.Crews.TryGetValue(cid, out crew))
                return true;
            var exactMatches = new List<CrewRecord>();
            var prefixMatches = new List<CrewRecord>();
            foreach (var c in Database.Crews.Values)
            {
                if (c == null) continue;
                if (string.Equals(c.Name, token, StringComparison.OrdinalIgnoreCase))
                    exactMatches.Add(c);
                else if (c.CrewId.ToString("N").StartsWith(token, StringComparison.OrdinalIgnoreCase))
                    prefixMatches.Add(c);
            }
            if (exactMatches.Count == 1) { crew = exactMatches[0]; return true; }
            if (exactMatches.Count > 1)
            {
                error = "Multiple crews share name \"" + SanitizeForLog(token) + "\"; specify CrewId.";
                return false;
            }
            if (prefixMatches.Count == 1) { crew = prefixMatches[0]; return true; }
            if (prefixMatches.Count > 1)
            {
                error = "Ambiguous CrewId prefix \"" + SanitizeForLog(token) + "\".";
                return false;
            }
            error = "Crew not found: " + SanitizeForLog(token);
            return false;
        }

        private static string[] SplitQuotedTokens(string raw)
        {
            var result = new List<string>();
            if (string.IsNullOrWhiteSpace(raw)) return Array.Empty<string>();
            var cur = new StringBuilder();
            bool inQuotes = false;
            bool tokenStarted = false;
            for (int i = 0; i < raw.Length; i++)
            {
                char ch = raw[i];
                if (ch == '"')
                {
                    inQuotes = !inQuotes;
                    tokenStarted = true;
                    continue;
                }
                if (char.IsWhiteSpace(ch) && !inQuotes)
                {
                    if (tokenStarted || cur.Length > 0)
                    {
                        result.Add(cur.ToString());
                        cur.Length = 0;
                        tokenStarted = false;
                    }
                    continue;
                }
                cur.Append(ch);
                tokenStarted = true;
            }
            if (tokenStarted || cur.Length > 0)
                result.Add(cur.ToString());
            return result.ToArray();
        }

        private void DisconnectPendingHandshakeSessionsForDrain()
        {
#if !THUNDERSTORE
            ModSharing?.AbortAllUploads(_transport);
#endif
            var pending = new List<uint>();
            foreach (var sess in _sessionsById.Values)
            {
                if (sess.Stage == PeerJoinStage.Connected || sess.Stage == PeerJoinStage.CheckingMods)
                    pending.Add(sess.SessionId);
            }
            for (int i = 0; i < pending.Count; i++)
            {
                _transport.DisconnectPeer(pending[i], RejectReason.SessionLocked, "Server is shutting down.");
                OnPeerDisconnected(pending[i], "server-drain");
            }
        }

        private void DisconnectNonWhitelistedPeers()
        {
            var toKick = new List<uint>();
            foreach (var sess in _sessionsById.Values)
            {
                Guid effPid = sess.EffectivePlayerId;
                string effPubKey = sess.EffectivePubKeyHex;
                if (sess.Stage == PeerJoinStage.Connected || effPid == Guid.Empty)
                    continue;
                if (!Identity.IsAdmin(effPid, effPubKey) &&
                    !Identity.IsWhitelisted(effPid, effPubKey))
                {
                    toKick.Add(sess.SessionId);
                }
            }
            for (int i = 0; i < toKick.Count; i++)
            {
                _transport.DisconnectPeer(toKick[i], RejectReason.SessionLocked, "Player is not on the server allowlist.");
                OnAdminPeerDisconnected(toKick[i], "admin-whitelist");
            }
        }

        internal static int RunOfflineResetPlayer(
            string worldDir,
            ServerConfig cfg,
            string rawTarget,
            out string jsonResult,
            out string errorMessage)
        {
            jsonResult = "";
            errorMessage = "";
            string cleanTarget = (rawTarget ?? "").Trim();
            if (!IdentityStore.TryNormalizePersistentIdentifier(cleanTarget, out string normalizedTarget) ||
                (!Guid.TryParse(normalizedTarget, out Guid targetPid) &&
                 !IdentityStore.TryDerivePlayerIdFromHexKey(normalizedTarget, out targetPid)) ||
                targetPid == Guid.Empty)
            {
                errorMessage = "Invalid target identifier. Specify a PlayerId GUID or 64-character public key hex.";
                return 2;
            }

            if (string.IsNullOrWhiteSpace(worldDir) ||
                (!File.Exists(Path.Combine(worldDir, "current.manifest")) &&
                 !File.Exists(Path.Combine(worldDir, "previous.manifest")) &&
                 !HasExistingCheckpointArtifacts(worldDir)))
            {
                errorMessage = "World directory does not contain an existing initialized world.";
                return 2;
            }

            CheckpointWriter lockedCheckpoints = null;
            try
            {
                lockedCheckpoints = new CheckpointWriter(worldDir);
                lockedCheckpoints.AcquireWorldLock();
            }
            catch (IOException)
            {
                try { lockedCheckpoints?.Dispose(); } catch { }
                errorMessage = "World directory is currently locked by another SailwindCoop.Server process.";
                return 3;
            }

            WorldServerHost host = null;
            try
            {
                if (CheckpointWriter.RequiresNativeSocketMutationFence(worldDir))
                {
                    errorMessage = "This server can inspect native lamp socket worlds, but cannot modify them yet.";
                    return 2;
                }
                host = new WorldServerHost(worldDir, new OfflineNoOpTransport(), cfg, lockedCheckpoints, offlineMaintenanceMode: true, standardStandaloneWorlds: true);
                if (!host.Database.Players.TryGetValue(targetPid, out PlayerRecord existingPlayer) || existingPlayer == null)
                {
                    errorMessage = "Player record not found in world database: " + targetPid.ToString("N");
                    host.SimulateCrashDispose();
                    host = null;
                    return 2;
                }

                string targetName = SanitizeForLog(existingPlayer.Name);
                string summary = host.ExecuteAdminCommand("reset-player " + targetPid.ToString("N"));
                if (host.Database.Players.ContainsKey(targetPid))
                {
                    errorMessage = string.IsNullOrWhiteSpace(summary) ? "Reset-player failed to remove player record." : summary;
                    host.SimulateCrashDispose();
                    host = null;
                    return 2;
                }

                GenerationManifest manifest = host.WriteAndPruneCheckpoint();
                host._skipShutdownCheckpoint = true;
                host.Dispose();
                host = null;

                jsonResult = SimpleJson.SerializeObject(new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "ok", true },
                    { "playerId", targetPid.ToString("N") },
                    { "name", targetName },
                    { "generation", manifest != null ? manifest.Generation : 0L },
                    { "summary", summary ?? "" },
                }, pretty: false);
                return 0;
            }
            catch (Exception ex)
            {
                errorMessage = "Offline reset-player failed: " + ex.Message;
                try { host?.SimulateCrashDispose(); } catch { }
                return 2;
            }
            finally
            {
                try { if (host != null) host.SimulateCrashDispose(); } catch { }
                // Ownership transfers to the host only after a successful
                // open. Ensure the preflight-return and error paths release it.
                lockedCheckpoints.Dispose();
            }
        }

    }
}
