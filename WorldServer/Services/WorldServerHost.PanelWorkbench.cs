#if HEADLESS_SERVER
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using SailwindCoop.Net;
using UnityEngine;
using Row = System.Collections.Generic.Dictionary<string, object>;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        // This is the dedicated server's local stdin/file RPC principal, not a game
        // player's identity. No packet route, game actor, raw console or plugin dispatch.
        // Called only on the server thread by DedicatedServerApp. A new process/world
        // gets a fresh run, and session-only receipts never claim durable publication.
        private const int PanelWorkbenchMaxOperations = 2048, PanelWorkbenchMaxAudit = 128;
        private const long PanelWorkbenchPreviewMs = 60000;
        private Guid _panelWorkbenchRun;
        private string _panelWorkbenchWorld;
        private ulong _panelWorkbenchEpoch;
        private long _panelWorkbenchBudgetAt;
        private long _panelWorkbenchNoticePruneAt;
        private int _panelWorkbenchBudget;
        private readonly Dictionary<Guid, PanelWorkbenchOperation> _panelWorkbenchOperations = new Dictionary<Guid, PanelWorkbenchOperation>();
        private readonly Queue<Row> _panelWorkbenchAudit = new Queue<Row>();

        private sealed class PanelWorkbenchOperation
        {
            internal string Action, Fingerprint, Confirm;
            internal byte[] Payload;
            internal object PreparedState;
            internal long ExpiresAt;
            internal Row Preview, Terminal;
        }

        // The console's queued file RPC runs before Tick. Do not rely on the
        // next periodic LAB health check or on an earlier healthy preview.
        private bool PanelRpcLabHealthy() => (_adminLabProvision == null && !AdminLabFence.IsLab(Database)) ||
            AdminLabHealth(force: true);

        private bool PanelWorkbenchAvailable => !_disposed && !_offlineMaintenanceMode &&
            !PreparingStop && !IsDraining && _finalDrainPhase == FinalDrainPhase.NotStarted &&
            !RequiresStorageRecovery && !Wal.HasOpenFrame && PanelRpcLabHealthy();

        private void AddPanelWorkbenchCapabilities(Row status)
        {
            if (!PanelWorkbenchAvailable)
            {
                // No legacy capability fallback for a lost private LAB.
                if (_adminLabProofLost || AdminLabFence.IsLab(Database))
                    status["worldAdminCapabilities"] = new List<string>();
                if (IsDraining)
                {
                    status["draining"] = true;
                    if (SimpleJson.GetString(status, "state", "") == "running") status["state"] = "draining";
                }
                return;
            }
            if (!(status["worldAdminCapabilities"] is List<string> caps)) return;
            caps.Add("players.reset.v1");
            caps.Add("workbench.status.v1");
            caps.Add("workbench.map.v1");
            caps.Add("workbench.environment.v1");
            caps.Add("workbench.receipts.v1");
            if(PanelInspectWorld(out _))caps.Add("workbench.inspect.v2");
            caps.Add("workbench.notice.v2");
            caps.Add("workbench.give-boat.v1");
        }

        private void EnsurePanelWorkbenchRun()
        {
            if (_panelWorkbenchRun != Guid.Empty && Database.WorldId == _panelWorkbenchWorld &&
                Database.WorldEpoch == _panelWorkbenchEpoch) return;
            _panelWorkbenchRun = Guid.NewGuid();
            _panelWorkbenchWorld = Database.WorldId;
            _panelWorkbenchEpoch = Database.WorldEpoch;
            _panelWorkbenchOperations.Clear();
            _panelWorkbenchAudit.Clear();
        }

        private Row PanelWorkbenchScope()
            => new Row
            {
                ["world"] = Database.WorldId,
                ["worldEpoch"] = Database.WorldEpoch.ToString(CultureInfo.InvariantCulture),
                ["runId"] = _panelWorkbenchRun.ToString("N"),
            };

        private Row PanelWorkbenchError(string code, string message = null)
        {
            var row = PanelWorkbenchScope();
            row["error"] = code;
            row["code"] = code;
            if (!string.IsNullOrEmpty(message)) row["message"] = message;
            return row;
        }

        private static bool PanelFields(Row request, params string[] extra)
        {
            if (request == null || !PanelInt(request, "version", 1, 1, out _) ||
                !PanelText(request, "entity", out string entity) || entity != "workbench") return false;
            foreach (string key in request.Keys)
                if (key != "version" && key != "entity" && key != "mode" && !extra.Contains(key, StringComparer.Ordinal))
                    return false;
            return true;
        }

        private static bool PanelText(Row request, string key, out string value)
        {
            value = null;
            if (!request.TryGetValue(key, out object raw) || !(raw is string text) || text.Length > 128) return false;
            value = text;
            return true;
        }

        private static bool PanelGuid(Row request, string key, out Guid value)
        {
            value = Guid.Empty;
            return PanelText(request, key, out string text) && Guid.TryParseExact(text, "N", out value) && value != Guid.Empty;
        }

        private static bool PanelInt(Row request, string key, int min, int max, out int value)
        {
            value = 0;
            if (!request.TryGetValue(key, out object raw)) return false;
            long number;
            if (raw is long l) number = l;
            else if (raw is int i) number = i;
            else return false;
            if (number < min || number > max) return false;
            value = (int)number;
            return true;
        }

        private static bool PanelHour(Row request, out float value)
        {
            value = 0;
            if (!request.TryGetValue("hour", out object raw)) return false;
            double number;
            if (raw is double d) number = d;
            else if (raw is float f) number = f;
            else if (raw is long l) number = l;
            else if (raw is int i) number = i;
            else return false;
            if (double.IsNaN(number) || double.IsInfinity(number) || number < 0 || number >= 24) return false;
            value = (float)number;
            return value >= 0 && value < 24;
        }

        private static bool PanelPage(Row request, out int offset, out int limit)
        {
            offset = 0; limit = 25;
            return (!request.ContainsKey("offset") || PanelInt(request, "offset", 0, 1000000, out offset)) &&
                (!request.ContainsKey("limit") || PanelInt(request, "limit", 1, 50, out limit));
        }

        // Called from the ordinary dedicated tick, as well as local RPC.
        // Expiry is real monotonic time even when the game clock is paused
        // or adjusted. Only the existing bounded technical ledger is visited.
        private void TickPanelWorkbenchNotices(long realNow)
        {
            if(_panelWorkbenchOperations.Count==0||realNow<_panelWorkbenchNoticePruneAt)return;
            _panelWorkbenchNoticePruneAt=realNow+1000;
            foreach(var entry in _panelWorkbenchOperations.Values)
                if(entry.Action=="notice"&&realNow>=entry.ExpiresAt)
                { entry.PreparedState=null;entry.Preview=null; }
        }

        private Row RunPanelWorkbench(Row request)
        {
            if (!PanelWorkbenchAvailable) return AdminError("busy");
            EnsurePanelWorkbenchRun();
            long now = ClockMs;
            TickPanelWorkbenchNotices(now);
            if (now - _panelWorkbenchBudgetAt >= 1000)
            {
                _panelWorkbenchBudgetAt = now;
                _panelWorkbenchBudget = 0;
            }
            if (_panelWorkbenchBudget++ >= 12) return PanelWorkbenchError("busy");
            if (!PanelText(request, "mode", out string mode)) return PanelWorkbenchError("invalid");
            switch (mode)
            {
                case "reset-player":
                {
                    if (!PanelFields(request, "playerId", "world") || !PanelGuid(request, "playerId", out Guid playerId) ||
                        !PanelText(request, "world", out string world)) return PanelWorkbenchError("invalid");
                    lock (WalTx.SyncRoot)
                    {
                        if (!PanelWorkbenchAvailable) return PanelWorkbenchError("busy");
                        if (world != Database.WorldId) return PanelWorkbenchError("conflict");
                        if (!Database.Players.ContainsKey(playerId))
                            return PanelWorkbenchError("resetFailed", "Player record not found.");
                        // Only the parsed GUID reaches the same command used by offline maintenance.
                        string reply = ExecuteAdminCommand("reset-player " + playerId.ToString("N"));
                        EmitLog("[Admin] " + reply);
                        if (Database.Players.ContainsKey(playerId)) return PanelWorkbenchError("resetFailed", reply);
                        Row result = PanelWorkbenchScope();
                        result["applied"] = true;
                        result["playerId"] = playerId.ToString("N");
                        result["message"] = reply;
                        return result;
                    }
                }
                case "status":
                    if (!PanelFields(request)) return PanelWorkbenchError("invalid");
                    lock (WalTx.SyncRoot) return PanelWorkbenchAvailable ? PanelWorkbenchStatus() : PanelWorkbenchError("busy");
                case "list":
                    if (PanelText(request, "action", out string giftCatalogAction) && giftCatalogAction == "give-boat-catalog") return PanelGiftCatalog(request);
                    if (!PanelText(request, "action", out string action) || !PanelPage(request, out int offset, out int limit))
                        return PanelWorkbenchError("invalid");
                    if (action == "audit" && PanelFields(request, "action", "offset", "limit"))
                        return PanelWorkbenchPage(_panelWorkbenchAudit.Reverse().Skip(offset).Take(limit).Select(x => new Row(x)).ToList(), _panelWorkbenchAudit.Count);
                    if (action == "map" && PanelFields(request, "action", "kind", "offset", "limit") && PanelText(request, "kind", out string kind))
                        lock (WalTx.SyncRoot) return PanelWorkbenchAvailable ? PanelWorkbenchMap(kind, offset, limit) : PanelWorkbenchError("busy");
                    return PanelWorkbenchError("invalid");
                case "inspect":
                    return RunPanelInspect(request);
                case "preview":
                case "apply":
                    return RunPanelWorkbenchMutation(request, mode == "preview", now);
                case "operation":
                    if (!PanelFields(request, "runId", "operationId") || !PanelGuid(request, "runId", out Guid run) ||
                        !PanelGuid(request, "operationId", out Guid op)) return PanelWorkbenchError("invalid");
                    if (run != _panelWorkbenchRun || !_panelWorkbenchOperations.TryGetValue(op, out var prepared))
                        return PanelGiftReceipt(run,op) ?? PanelMutationReply(op, AdminWorkbenchCode.Unknown, "Session receipt unavailable; inspect the world. Do not retry an uncertain operation.");
                    if (prepared.Terminal != null) return prepared.Action=="give-boat" ? PanelGiftReceipt(run,op) ?? new Row(prepared.Terminal) : new Row(prepared.Terminal);
                    return PanelMutationReply(op, now >= prepared.ExpiresAt ? AdminWorkbenchCode.Expired : AdminWorkbenchCode.Pending,
                        "Preview only; no action confirmed.");
                default:
                    return PanelWorkbenchError("unsupported");
            }
        }

        private Row PanelWorkbenchStatus()
        {
            Row row = PanelWorkbenchScope();
            row["paused"] = _paused;
            row["pauseRevision"] = _pauseRevision;
            row["gameDay"] = Database.GameDay;
            row["timeOfDay"] = Database.TimeOfDay;
            row["sleepWarp"] = _serverSleepWarpActive;
            row["marketContinuation"] = ModCompat?.HasNativeMarketContinuation == true;
            row["checkpointGeneration"] = Checkpoints.CurrentGeneration;
            row["serverTick"] = Database.ServerTick;
            row["players"] = PlayingCount;
            row["connected"] = _sessionsById.Count;
            row["bubbles"] = Clusterer.CurrentBubbles.Count;
            row["vessels"] = Database.Vessels.Count;
            row["items"] = Database.Items.Count;
            var diagnostic = AdminReadDiagnostic(null, new AdminWorkbenchRequest());
            if (diagnostic.Code == AdminWorkbenchCode.Ok && AdminEnvironmentWire.TryReadDiagnostic(diagnostic.Payload, out var sample))
                row["diagnostics"] = new Row
                {
                    ["capturedUtcMs"] = sample.CapturedUtcMs,
                    ["tickSamples"] = sample.TickSamples, ["tickP95Ms"] = sample.TickP95Ms, ["tickP99Ms"] = sample.TickP99Ms,
                    ["pollGapMaxMs"] = sample.PollGapMaxMs, ["checkpointBlockedMaxMs"] = sample.CheckpointBlockedMaxMs,
                    ["joinSamples"] = sample.JoinSamples, ["joinP95Ms"] = sample.JoinP95Ms, ["catchUpMessages"] = sample.CatchUpMessages
                };
            return row;
        }

        private Row PanelWorkbenchPage(List<Row> rows, int total)
        {
            Row result = PanelWorkbenchScope();
            result["rows"] = rows;
            result["total"] = total;
            result["stampMs"] = Math.Max(0, CurrentLogicMs());
            return result;
        }

        private static Row PanelMapRow(string kind, string id, string name, Vector3 pos, string source, uint bubbleId, uint epoch)
            => new Row
            {
                ["kind"] = kind, ["id"] = id, ["name"] = AdminObservationWire.BoundName(name ?? ""),
                ["x"] = pos.x, ["y"] = pos.y, ["z"] = pos.z, ["source"] = source,
                ["bubbleId"] = bubbleId, ["epoch"] = epoch
            };

        private Row PanelWorkbenchMap(string kind, int offset, int limit)
        {
            var rows = new List<Row>(limit);
            int total = 0;
            long now = Math.Max(0, CurrentLogicMs());
            bool inspect=PanelInspectWorld(out Guid inspectWorld);
            bool InPage() { int index = total++; return index >= offset && rows.Count < limit; }
            switch (kind)
            {
                case "player":
                    foreach (var s in _sessionsByNetId.Values.OrderBy(x => x.NetId))
                    {
                        if (s.Stage != PeerJoinStage.Playing || s.NetId <= 1 || s.PlayerId == Guid.Empty || !IsReasonablePos(s.Routing.RealPos)) continue;
                        if (!InPage()) continue;
                        // A hull-local player sample or a derived routing pose is
                        // not a fresh real-world receipt. Require the exact scope
                        // and the uncomposed position; otherwise remain LastKnown.
                        bool live = s.HasMirrorPose && s.MirrorPoseAt <= now && now - s.MirrorPoseAt <= 5000 &&
                            s.MirrorPoseVessel==Guid.Empty && s.AboardBoatIndex==0 && s.MirrorPose.Equals(s.Routing.RealPos) &&
                            Database.Players.TryGetValue(s.PlayerId,out var support) && support.SupportKind!=SupportAnchorKind.Vessel &&
                            s.MirrorPoseBubble == s.Routing.BubbleId && s.MirrorPoseEpoch == s.Routing.BubbleEpoch &&
                            s.Routing.BubbleId != 0 && Clusterer.CurrentBubbles.TryGetValue(s.Routing.BubbleId,out var current) &&
                            current.BubbleEpoch==s.Routing.BubbleEpoch && current.MemberNetIds.Contains(s.NetId);
                        Row row = PanelMapRow(kind, s.PlayerId.ToString("N"), s.PlayerName, s.Routing.RealPos, live?"live":"lastKnown", s.Routing.BubbleId, s.Routing.BubbleEpoch);
                        row["netId"] = s.NetId;
                        if(inspect)AddPanelTarget(row,PanelPlayerTarget(inspectWorld,s));
                        rows.Add(row);
                    }
                    break;
                case "vessel":
                    foreach (var vessel in Database.Vessels.Values.Where(ValidObservationVessel).OrderBy(x => x.BoatIndex))
                    {
                        if (!InPage()) continue;
                        uint epoch = Clusterer.CurrentBubbles.TryGetValue(vessel.AssignedBubbleId, out ActiveBubble bubble)?
                            bubble.BubbleEpoch:0;
                        // As in the inspector, the server's vessel pose is
                        // LastKnown. Simulated membership is not proof of motion
                        // from the current holder, and a source tick is only an
                        // estimate (especially across handover), not receipt age.
                        Row row = PanelMapRow(kind, vessel.VesselId.ToString("N"), string.IsNullOrEmpty(vessel.CustomName) ?
                            "Vessel #" + vessel.BoatIndex : vessel.CustomName, vessel.RealPos, "lastKnown", vessel.AssignedBubbleId, epoch);
                        row["boat"] = vessel.BoatIndex;
                        row["generation"] = vessel.Generation;
                        if(inspect)AddPanelTarget(row,PanelVesselTarget(inspectWorld,vessel));
                        rows.Add(row);
                    }
                    break;
                case "bubble":
                    foreach (var bubble in Clusterer.CurrentBubbles.Values.OrderBy(x => x.BubbleId))
                    {
                        if (bubble.BubbleId == 0 || bubble.BubbleEpoch == 0 || !IsReasonablePos(bubble.Centroid)) continue;
                        if (!InPage()) continue;
                        Row row = PanelMapRow(kind, bubble.BubbleId.ToString(CultureInfo.InvariantCulture), "Bubble #" + bubble.BubbleId,
                            bubble.Centroid, "metadata", bubble.BubbleId, bubble.BubbleEpoch);
                        row["ageBasis"]="metadata";
                        row["leader"] = bubble.LeaderNetId;
                        row["count"] = bubble.MemberNetIds.Count;
                        if(inspect)AddPanelTarget(row,PanelBubbleTarget(inspectWorld,bubble));
                        rows.Add(row);
                    }
                    break;
                default: return PanelWorkbenchError("invalid");
            }
            return PanelWorkbenchPage(rows, total);
        }

        private Row RunPanelWorkbenchMutation(Row request, bool preview, long now)
        {
            if (!PanelGuid(request, "runId", out Guid run) || !PanelGuid(request, "operationId", out Guid operation) ||
                !PanelText(request, "action", out string action)) return PanelWorkbenchError("invalid");
            if (run != _panelWorkbenchRun) return PanelWorkbenchError(preview ? "conflict" : "unknown", "The world workbench run changed.");
            if(action=="give-boat")return RunPanelGiftMutation(request,preview,now,run,operation);
            string[] keys;
            byte[] payload;
            string confirm;
            Guid noticeTarget=Guid.Empty;
            bool noticeAll=false,noticeWarning=false;
            string noticeText=null;
            if (action == "pause" && request.TryGetValue("paused", out object desired) && desired is bool pause)
            {
                keys = new[] { "action", "runId", "operationId", "paused" };
                payload = new[] { (byte)(pause ? 1 : 0) };
                confirm = pause ? "PAUSE" : "RESUME";
            }
            else if (action == "calendar" && PanelInt(request, "day", 1, int.MaxValue - 1, out int day) && PanelHour(request, out float hour))
            {
                keys = new[] { "action", "runId", "operationId", "day", "hour" };
                payload = AdminEnvironmentWire.Calendar(day, hour);
                confirm = "ADVANCE";
            }
            else if(action=="notice"&&request.TryGetValue("all",out var allRaw)&&allRaw is bool all&&
                request.TryGetValue("warning",out var warningRaw)&&warningRaw is bool warning&&
                PanelText(request,"text",out noticeText)&&!string.IsNullOrWhiteSpace(noticeText)&&noticeText.Length<=64&&
                AdminSupportWire.ValidText(noticeText)&&
                (all?!request.ContainsKey("targetId")&&!warning:PanelGuid(request,"targetId",out noticeTarget)))
            {
                noticeAll=all;noticeWarning=warning;
                keys=all?new[]{"action","runId","operationId","all","warning","text"}:
                    new[]{"action","runId","operationId","all","warning","text","targetId"};
                // Hash canonical wire intent for replay matching. No raw notice
                // remains in the technical receipt after submit or expiry.
                payload=SHA256.HashData(AdminSupportWire.Notice(noticeTarget,noticeText,noticeAll,noticeWarning));
                confirm="SEND";
            }
            else return PanelWorkbenchError("invalid");
            string fingerprint = null, providedConfirm = null;
            if (!preview)
            {
                keys = keys.Concat(new[] { "fingerprint", "confirm" }).ToArray();
                if (!PanelText(request, "fingerprint", out fingerprint) || !PanelText(request, "confirm", out providedConfirm))
                    return PanelWorkbenchError("invalid");
            }
            if (!PanelFields(request, keys)) return PanelWorkbenchError("invalid");

            if (_panelWorkbenchOperations.TryGetValue(operation, out PanelWorkbenchOperation existing))
            {
                if (existing.Action != action || !existing.Payload.SequenceEqual(payload))
                    return PanelWorkbenchError("conflict", "Operation ID already has a different intent.");
                if (!preview && (existing.Fingerprint != fingerprint || existing.Confirm != providedConfirm))
                    return PanelWorkbenchError("conflict", "Exact preview and confirmation are required.");
                if (existing.Terminal != null) return new Row(existing.Terminal);
                if (now >= existing.ExpiresAt)
                {
                    existing.PreparedState = null;
                    if(action=="notice")existing.Preview=null;
                    return PanelWorkbenchError("expired", "Preview expired; no action taken.");
                }
                if (preview) return new Row(existing.Preview);

                if (!PanelWorkbenchAvailable) return PanelWorkbenchError("busy");
                // Mark before calling the shared domain kernel: an exception or
                // re-entrant publication may happen after a committed side effect.
                existing.Terminal = PanelMutationReply(operation, AdminWorkbenchCode.Unknown,
                    "Action outcome is unknown; inspect current state before issuing a new operation.");
                try
                {
                    AdminWorkbenchReply reply;
                    if(action=="notice")reply=SupportPanelApplyNotice(existing.PreparedState);
                    else
                    {
                        var typed = new AdminWorkbenchRequest { ActionId = "env." + action, Payload = existing.Payload, Phase = AdminWorkbenchPhase.Apply };
                        reply = action == "pause" ? AdminApplyPause(null, typed, existing.PreparedState) :
                            AdminApplyCalendar(null, typed, existing.PreparedState);
                    }
                    existing.Terminal = PanelMutationReply(operation, reply.Code, reply.Message);
                }
                catch (Exception ex)
                {
                    if(action!="notice")EmitLog("[PanelWorkbench] local-panel action " + action + " outcome unknown: " + ex.GetType().Name);
                }
                existing.PreparedState = null;
                if(action=="notice")existing.Preview=null;
                else RecordPanelWorkbenchMutation(operation, action, (string)existing.Terminal["code"]);
                return new Row(existing.Terminal);
            }
            if (!preview) return PanelWorkbenchError("unknown", "Preview or receipt unavailable. Do not retry an uncertain action.");
            if (_panelWorkbenchOperations.Count >= PanelWorkbenchMaxOperations)
            {
                // Never evict active previews. Once all are terminal/expired rotate
                // the entire namespace. Old captures cannot pass with the original
                // run even if an operation ID is reused in a new explicit preview.
                if (_panelWorkbenchOperations.Values.Any(x => x.Terminal == null && now < x.ExpiresAt))
                    return PanelWorkbenchError("busy", "Too many pending previews.");
                _panelWorkbenchRun = Guid.NewGuid();
                _panelWorkbenchOperations.Clear();
                return PanelWorkbenchError("conflict", "Receipt window rotated. Refresh; prior run receipts are unavailable.");
            }
            AdminWorkbenchPrepared prepared;
            bool beforePaused;
            int beforeDay;
            float beforeHour;
            int noticeRecipients=0;
            string noticeName=null;
            lock (WalTx.SyncRoot)
            {
                if (!PanelWorkbenchAvailable) return PanelWorkbenchError("busy");
                beforePaused = _paused;
                beforeDay = Database.GameDay;
                beforeHour = Database.TimeOfDay;
                if(action=="notice")
                {
                    var reply=SupportPanelPrepareNotice(noticeTarget,noticeAll,noticeWarning,noticeText,out object state);
                    prepared=new AdminWorkbenchPrepared(reply,state);
                    if(reply.Code==AdminWorkbenchCode.Prepared&&!SupportPanelNoticeDetails(state,out noticeRecipients,out noticeName))
                        return PanelMutationReply(operation,AdminWorkbenchCode.Conflict,"Recipient preview unavailable.");
                }
                else
                {
                    var typed = new AdminWorkbenchRequest { ActionId = "env." + action, Payload = payload, Phase = AdminWorkbenchPhase.Prepare };
                    prepared = action == "pause" ? AdminPreparePause(null, typed) : AdminPrepareCalendar(null, typed);
                }
            }
            if (prepared.Reply.Code != AdminWorkbenchCode.Prepared)
                return PanelMutationReply(operation, prepared.Reply.Code, prepared.Reply.Message);

            // The token is an opaque nonce attached to immutable server-side state,
            // not a user-provided hash or a promise to execute after restart.
            fingerprint = Guid.NewGuid().ToString("N");
            Row result = PanelMutationReply(operation, AdminWorkbenchCode.Prepared, prepared.Reply.Message);
            result["fingerprint"] = fingerprint;
            result["blocked"] = Array.Empty<string>();
            result["confirmText"] = confirm;
            result["expiresInMs"] = PanelWorkbenchPreviewMs;
            result["receiptDurability"] = "runOnly";
            result["action"] = action;
            result["beforePaused"] = beforePaused;
            result["beforeDay"] = beforeDay;
            result["beforeHour"] = beforeHour;
            if (action == "pause") result["paused"] = payload[0] == 1;
            else if(action=="notice")
            {
                result["all"]=noticeAll;result["warning"]=noticeWarning;result["text"]=noticeText;
                result["recipientCount"]=noticeRecipients;result["targetName"]=noticeName;
                if(!noticeAll)result["targetId"]=noticeTarget.ToString("N");
            }
            else
            {
                AdminEnvironmentWire.TryCalendar(payload, out int targetDay, out float targetHour);
                result["day"] = targetDay; result["hour"] = targetHour;
            }
            _panelWorkbenchOperations.Add(operation, new PanelWorkbenchOperation
            {
                Action = action, Payload = payload, Fingerprint = fingerprint, Confirm = confirm,
                PreparedState = prepared.State, ExpiresAt = now + PanelWorkbenchPreviewMs, Preview = result
            });
            return new Row(result);
        }

        private Row PanelMutationReply(Guid operation, AdminWorkbenchCode code, string message)
        {
            Row row = PanelWorkbenchScope();
            string name = code.ToString().ToLowerInvariant();
            row["code"] = name;
            row["operationId"] = operation.ToString("N");
            row["message"] = message ?? "";
            row["receiptDurability"] = "runOnly";
            if (code == AdminWorkbenchCode.Applied) row["applied"] = true;
            else if (code != AdminWorkbenchCode.Prepared) row["error"] = name;
            row["paused"] = _paused;
            row["pauseRevision"] = _pauseRevision;
            row["gameDay"] = Database.GameDay;
            row["timeOfDay"] = Database.TimeOfDay;
            return row;
        }

        private void RecordPanelWorkbenchMutation(Guid operation, string action, string code)
        {
            if (_panelWorkbenchAudit.Count >= PanelWorkbenchMaxAudit) _panelWorkbenchAudit.Dequeue();
            _panelWorkbenchAudit.Enqueue(new Row
            {
                ["principal"] = "local-panel", ["runId"] = _panelWorkbenchRun.ToString("N"),
                ["operationId"] = operation.ToString("N"), ["action"] = action, ["code"] = code,
                ["utcMs"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            });
            EmitLog("[PanelWorkbench] local-panel " + action + " " + operation.ToString("N") + " " + code);
        }
    }
}
#endif
