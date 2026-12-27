using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using SailwindCoop.Net;
using LiteNetLib;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        private readonly Queue<AdminDiagnosticMark> _adminDiagnosticMarks = new Queue<AdminDiagnosticMark>();
        private long _adminDiagnosticMarkSequence;
        private long _adminDiagnosticSampleAt;
        private AdminDiagnosticSnapshot _adminDiagnosticSample;

        partial void RegisterAdminEnvironment(AdminWorkbenchRegistry registry)
        {
            registry.AddRead("env.status", AdminReadEnvironment);
            RegisterAdminWeather(registry);
            registry.AddWrite("env.pause", false, AdminPreparePause, AdminApplyPause);
            registry.AddWrite("env.calendar", false, AdminPrepareCalendar, AdminApplyCalendar);
            registry.AddWrite("env.storm", false, AdminPrepareStorm, AdminApplyStorm, AdminStormStatus);
            registry.AddRead("diag.snapshot", AdminReadDiagnostic);
            registry.AddWrite("diag.mark", false, AdminPrepareDiagnosticMark, AdminApplyDiagnosticMark);
            registry.AddWrite("diag.recipe", true, AdminPrepareRecipe, AdminApplyRecipe, minRole: AdminWorkbenchRole.Tester);
        }

        private static bool NoEnvironmentPayload(AdminWorkbenchRequest req) => req.Payload == null || req.Payload.Length == 0;
        private static AdminWorkbenchPrepared EnvironmentReject(AdminWorkbenchCode code, string message) =>
            new AdminWorkbenchPrepared(new AdminWorkbenchReply(code, message));

        private bool CanEditEnvironment => !_disposed && !PreparingStop && !IsDraining &&
            _finalDrainPhase == FinalDrainPhase.NotStarted && !Wal.HasOpenFrame;

        private AdminWorkbenchReply AdminReadEnvironment(WorldClientSession session, AdminWorkbenchRequest req)
        {
            if (!NoEnvironmentPayload(req)) return new AdminWorkbenchReply(AdminWorkbenchCode.Invalid, "No payload expected.");
            return EnvironmentReply(session, AdminWorkbenchCode.Ok,
                "Pause is global; networking, timers for connections and checkpoints continue. See Weather for current observations. Sustained wind/wave changes and single-step are not supported.");
        }

        private AdminWorkbenchReply EnvironmentReply(WorldClientSession session, AdminWorkbenchCode code, string message)
        {
            bool stormAvailable = TryStormScope(session, out var storm);
            var state = new AdminEnvironmentState(Database.GameDay, Database.TimeOfDay, _paused, _pauseRevision,
                _serverSleepWarpActive, ModCompat?.HasNativeMarketContinuation == true, stormAvailable,
                stormAvailable ? storm.Bubble : 0u, stormAvailable ? storm.Epoch : 0u);
            return new AdminWorkbenchReply(code, message, AdminEnvironmentWire.EncodeEnvironment(state));
        }

        private sealed class AdminPausePlan
        {
            internal bool Target, Source;
            internal uint Revision;
        }

        private AdminWorkbenchPrepared AdminPreparePause(WorldClientSession session, AdminWorkbenchRequest req)
        {
            if (req.Payload == null || req.Payload.Length != 1 || req.Payload[0] > 1)
                return EnvironmentReject(AdminWorkbenchCode.Invalid, "Expected explicit pause or resume.");
            if (!CanEditEnvironment) return EnvironmentReject(AdminWorkbenchCode.Conflict, "World storage is not available for a committed change.");
            bool target = req.Payload[0] == 1;
            return new AdminWorkbenchPrepared(EnvironmentReply(session, AdminWorkbenchCode.Prepared,
                target ? "Pause world time for all players. Connections and checkpoints continue." : "Resume world time for all players."),
                new AdminPausePlan { Target = target, Source = _paused, Revision = _pauseRevision });
        }

        private AdminWorkbenchReply AdminApplyPause(WorldClientSession session, AdminWorkbenchRequest req, object state)
        {
            Action publish;
            if (!(state is AdminPausePlan plan)) return new AdminWorkbenchReply(AdminWorkbenchCode.Invalid, "Invalid pause preview.");
            lock (WalTx.SyncRoot)
            {
                if (!CanEditEnvironment || plan.Source != _paused || plan.Revision != _pauseRevision)
                    return new AdminWorkbenchReply(AdminWorkbenchCode.Conflict, "Pause state changed; request a fresh preview.");
                // Reuse the same revision and authoritative publication as the legacy pause command.
                publish = ApplyWorldPausedChangeLocked(plan.Target);
            }
            publish?.Invoke();
            if (_paused != plan.Target) return EnvironmentReply(session, AdminWorkbenchCode.Partial, "Pause changed again during publication. Inspect current state.");
            return EnvironmentReply(session, AdminWorkbenchCode.Applied, _paused ? "World time paused." : "World time resumed.");
        }
        // Explicit calendar changes may return to the exact previous clock but
        // still advance mission deadlines, climate and cargo aging. Fence such
        // ABA changes independently of the pause revision and natural ticks.
        private ulong _adminCalendarRevision;
        internal void RecordExplicitCalendarEdit() => _adminCalendarRevision++;

        private sealed class AdminCalendarPlan
        {
            internal int SourceDay, TargetDay;
            internal float SourceHour, TargetHour;
            internal uint PauseRevision;
            internal ulong CalendarRevision;
        }

        private AdminWorkbenchPrepared AdminPrepareCalendar(WorldClientSession session, AdminWorkbenchRequest req)
        {
            if (!AdminEnvironmentWire.TryCalendar(req.Payload, out int day, out float hour))
                return EnvironmentReject(AdminWorkbenchCode.Invalid, "Expected a supported day and hour (0 <= hour < 24).");
            if (!CanEditEnvironment || !_paused || _serverSleepWarpActive)
                return EnvironmentReject(AdminWorkbenchCode.Conflict, "Pause the world, and finish any sleep warp first.");
            double delta = (day - (double)Database.GameDay) * 24.0 + hour - Database.TimeOfDay;
            if (delta <= 0 || delta > 365.0 * 24.0 || !CanEditCalendarDay(day))
                return EnvironmentReject(AdminWorkbenchCode.Invalid, "Calendar changes must advance by more than zero and at most 365 days. Rewind is unavailable.");
            string explanation = "Advance world calendar to day " + day + ", " + hour.ToString("0.####", CultureInfo.InvariantCulture) + "h (" +
                delta.ToString("+0.####", CultureInfo.InvariantCulture) + "h). Climate, mission deadlines, native markets, storage aging and forage can change. " +
                "This is not a physics step or a backup; ordinary checkpoint rules apply.";
            return new AdminWorkbenchPrepared(EnvironmentReply(session, AdminWorkbenchCode.Prepared, explanation),
                new AdminCalendarPlan { SourceDay = Database.GameDay, SourceHour = Database.TimeOfDay,
                    TargetDay = day, TargetHour = hour, PauseRevision = _pauseRevision, CalendarRevision = _adminCalendarRevision });
        }

        private AdminWorkbenchReply AdminApplyCalendar(WorldClientSession session, AdminWorkbenchRequest req, object state)
        {
            if (!(state is AdminCalendarPlan plan)) return new AdminWorkbenchReply(AdminWorkbenchCode.Invalid, "Invalid calendar preview.");
            lock (WalTx.SyncRoot)
            {
                if (!CanEditEnvironment || !_paused || _serverSleepWarpActive ||
                    plan.PauseRevision != _pauseRevision || plan.CalendarRevision != _adminCalendarRevision || plan.SourceDay != Database.GameDay ||
                    plan.SourceHour != Database.TimeOfDay || !CanEditCalendarDay(plan.TargetDay))
                    return new AdminWorkbenchReply(AdminWorkbenchCode.Conflict, "Calendar or pause state changed; request a fresh preview.");
                ApplyAdminCalendarChange(plan.TargetDay, plan.TargetHour, publishDayChange: true);
            }
            if (plan.SourceDay != plan.TargetDay && Events != null && Events.HasSubscribers<SailwindCoop.Server.Contracts.WorldDayChangedEvent>())
                Events.Publish(new SailwindCoop.Server.Contracts.WorldDayChangedEvent
                { PreviousDay = plan.SourceDay, NewDay = plan.TargetDay, TimeOfDay = plan.TargetHour });
            if (Database.GameDay != plan.TargetDay || Database.TimeOfDay != plan.TargetHour)
                return EnvironmentReply(session, AdminWorkbenchCode.Partial, "Calendar changed again during publication. Inspect current state.");
            return EnvironmentReply(session, AdminWorkbenchCode.Applied,
                "Calendar changed. The new clock is authoritative; durable publication follows normal checkpoint rules.");
        }
        private void ApplyAdminCalendarChange(int day, float hour, bool publishDayChange)
        {
            // Both the legacy debug command and typed game/web actions use this
            // kernel. Mark before any irreversible side effect.
            RecordExplicitCalendarEdit();
            int previous = Database.GameDay;
            Database.GameDay = day;
            RefreshClimateCalendar(previous);
            Database.TimeOfDay = hour;
            AdvanceMissionTimers(previous);
            AdvanceCargoStorageAge(previous);
            if (publishDayChange)
            {
                double nowHours = ModStateStore.TotalGameHours(day, hour);
                var expired = new List<int>();
                foreach (var spot in _forageRespawnHours)
                    if (spot.Value <= nowHours) expired.Add(spot.Key);
                foreach (int spot in expired) _forageRespawnHours.Remove(spot);
                // Discard the fractional natural-tick remainder, including a same-day edit.
                _clockProjection = hour;
                _clockProjectionDay = day;
                _clockRemainder = 0d;

            }
            BroadcastWorldClockState(CurrentLogicMs());
        }

        private sealed class AdminStormPlan
        {
            internal uint Bubble, Epoch, Leader, LeaderSession;
            internal Vector3 Position;
        }

        private bool TryStormScope(WorldClientSession session, out AdminStormPlan plan)
        {
            plan = null;
            if (_paused || session == null || session.Stage != PeerJoinStage.Playing || !IsReasonablePos(session.Routing.RealPos) ||
                !Clusterer.CurrentBubbles.TryGetValue(session.Routing.BubbleId, out ActiveBubble bubble) ||
                bubble == null || bubble.BubbleEpoch != session.Routing.BubbleEpoch ||
                !bubble.MemberNetIds.Contains(session.NetId) ||
                !_sessionsByNetId.TryGetValue(bubble.LeaderNetId, out WorldClientSession leader) ||
                leader == null || leader.Stage != PeerJoinStage.Playing || !leader.SupportsAdminWorkbenchV1 || !bubble.MemberNetIds.Contains(leader.NetId) ||
                leader.Routing.BubbleId != bubble.BubbleId || leader.Routing.BubbleEpoch != bubble.BubbleEpoch) return false;
            plan = new AdminStormPlan { Bubble = bubble.BubbleId, Epoch = bubble.BubbleEpoch, Leader = bubble.LeaderNetId,
                LeaderSession = leader.SessionId, Position = session.Routing.RealPos };
            return true;
        }

        private AdminWorkbenchPrepared AdminPrepareStorm(WorldClientSession session, AdminWorkbenchRequest req)
        {
            if (!NoEnvironmentPayload(req)) return EnvironmentReject(AdminWorkbenchCode.Invalid, "No position payload expected; use your current position.");
            if (!CanEditEnvironment || !TryStormScope(session, out var plan))
                return EnvironmentReject(AdminWorkbenchCode.Conflict, "Resume world time and ensure your bubble has a workbench-capable Unity leader.");
            return new AdminWorkbenchPrepared(new AdminWorkbenchReply(AdminWorkbenchCode.Prepared,
                "Request the nearest native storm at your current position in bubble #" + plan.Bubble +
                ". The Unity leader may be unable to apply it; no application acknowledgement exists."), plan);
        }

        private AdminWorkbenchReply AdminApplyStorm(WorldClientSession session, AdminWorkbenchRequest req, object state)
        {
            if (!(state is AdminStormPlan plan) || !CanEditEnvironment || !TryStormScope(session, out var current) ||
                current.Bubble != plan.Bubble || current.Epoch != plan.Epoch || current.Leader != plan.Leader ||
                current.LeaderSession != plan.LeaderSession || (current.Position - plan.Position).sqrMagnitude > 25f)
                return new AdminWorkbenchReply(AdminWorkbenchCode.Conflict, "Leader, scope or target position changed; request a fresh preview.");
            byte[] directive = AdminEnvironmentWire.ScopedStorm(plan.Position.x, plan.Position.y, plan.Position.z, plan.Bubble, plan.Epoch);
            _transport.SendToPeer(plan.LeaderSession, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered,
                new WorldAdminEnvelopeMsg { SubType = (ushort)WorldAdminSubType.DebugForceStorm, Payload = directive });
            return new AdminWorkbenchReply(AdminWorkbenchCode.Pending, "Storm requested from the bubble leader, but the effect is unconfirmed.");
        }

        private AdminWorkbenchReply AdminStormStatus(WorldClientSession session, AdminWorkbenchRequest req) =>
            new AdminWorkbenchReply(AdminWorkbenchCode.Unknown, "Native storm does not acknowledge application. Observe it in this bubble; do not retry an uncertain request automatically.");

        private void SendAdminStormRequest(uint leaderSession, Vector3 position)
        {
            byte[] payload = new byte[12];
            Buffer.BlockCopy(BitConverter.GetBytes(position.x), 0, payload, 0, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(position.y), 0, payload, 4, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(position.z), 0, payload, 8, 4);
            _transport.SendToPeer(leaderSession, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered,
                new WorldAdminEnvelopeMsg { SubType = (ushort)WorldAdminSubType.DebugForceStorm, Payload = payload });
        }

        private AdminWorkbenchReply AdminReadDiagnostic(WorldClientSession session, AdminWorkbenchRequest req)
        {
            if (!NoEnvironmentPayload(req)) return new AdminWorkbenchReply(AdminWorkbenchCode.Invalid, "No diagnostic payload expected.");
            long now = Stopwatch.GetTimestamp();
            if (_adminDiagnosticSample == null || now - _adminDiagnosticSampleAt >= Stopwatch.Frequency)
            {
                // Capture only when requested, at most once per second across all operators.
                // No panel dump, identifiers, per-player scans of the world's durable objects, or disk writes.
                var metrics = Storage.Performance.ToStatus();
                long queue = 0;
                foreach (var peer in _sessionsById.Values) queue += peer.CatchUpQueue.Count;
                _adminDiagnosticSample = new AdminDiagnosticSnapshot(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    Database.ServerTick, PlayingCount, _sessionsById.Count, Clusterer.CurrentBubbles.Count,
                    Checkpoints.CurrentGeneration, MetricLong(metrics, "tickWindowCount"),
                    MetricDouble(metrics, "tickP95Ms"), MetricDouble(metrics, "tickP99Ms"),
                    MetricDouble(metrics, "maxNetworkPollGapMs"), MetricDouble(metrics, "maxCheckpointBlockedMs"),
                    MetricLong(metrics, "connectToPlayingWindowCount"), MetricDouble(metrics, "connectToPlayingP95Ms"), queue,
                    Array.Empty<AdminDiagnosticMark>());
                _adminDiagnosticSampleAt = now;
            }
            return new AdminWorkbenchReply(AdminWorkbenchCode.Ok,
                "Redacted aggregate sample. Zero samples means unavailable, not zero lag. Marks are run-local; client FPS and remote physics are not measured here.",
                AdminEnvironmentWire.EncodeDiagnostic(_adminDiagnosticSample.WithMarks(_adminDiagnosticMarks)));
        }

        private static long MetricLong(Dictionary<string, object> metrics, string name) =>
            metrics.TryGetValue(name, out var value) ? Convert.ToInt64(value, CultureInfo.InvariantCulture) : 0L;
        private static double MetricDouble(Dictionary<string, object> metrics, string name) =>
            metrics.TryGetValue(name, out var value) ? Convert.ToDouble(value, CultureInfo.InvariantCulture) : 0d;

        private AdminWorkbenchPrepared AdminPrepareDiagnosticMark(WorldClientSession session, AdminWorkbenchRequest req)
        {
            if (req.Payload == null || req.Payload.Length != 1 || !AdminEnvironmentWire.IsMark((AdminDiagnosticMarkKind)req.Payload[0]))
                return EnvironmentReject(AdminWorkbenchCode.Invalid, "Select a predefined diagnostic mark. Free-text marks are not collected.");
            var kind = (AdminDiagnosticMarkKind)req.Payload[0];
            return new AdminWorkbenchPrepared(new AdminWorkbenchReply(AdminWorkbenchCode.Prepared,
                "Add a run-local diagnostic mark: " + kind + ". No world or checkpoint change."), kind);
        }

        private AdminWorkbenchReply AdminApplyDiagnosticMark(WorldClientSession session, AdminWorkbenchRequest req, object state)
        {
            if (!(state is AdminDiagnosticMarkKind kind) || !AdminEnvironmentWire.IsMark(kind))
                return new AdminWorkbenchReply(AdminWorkbenchCode.Invalid, "Invalid diagnostic mark.");
            var mark = RecordAdminDiagnosticMark(kind);
            return new AdminWorkbenchReply(AdminWorkbenchCode.Applied,
                "Diagnostic mark #" + mark.Sequence + " (" + kind + ") recorded for this run.");
        }

        private AdminDiagnosticMark RecordAdminDiagnosticMark(AdminDiagnosticMarkKind kind)
        {
            if (_adminDiagnosticMarks.Count >= AdminEnvironmentWire.MaxMarks) _adminDiagnosticMarks.Dequeue();
            var mark = new AdminDiagnosticMark(++_adminDiagnosticMarkSequence, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), Database.ServerTick, kind);
            _adminDiagnosticMarks.Enqueue(mark);
            return mark;
        }

        private sealed class AdminRecipePlan
        {
            internal uint PauseRevision;
            internal bool Paused;
            internal AdminRecipeStep[] Steps;
        }

        private AdminWorkbenchPrepared AdminPrepareRecipe(WorldClientSession session, AdminWorkbenchRequest req)
        {
            if (req.Payload == null || req.Payload.Length == 0 || req.Payload.Length > 8)
                return EnvironmentReject(AdminWorkbenchCode.Invalid, "A LAB recipe contains one to eight fixed steps.");
            if (!CanEditEnvironment) return EnvironmentReject(AdminWorkbenchCode.Conflict, "World storage unavailable.");
            var steps = new AdminRecipeStep[req.Payload.Length];
            for (int i = 0; i < steps.Length; i++)
            {
                steps[i] = (AdminRecipeStep)req.Payload[i];
                if (steps[i] < AdminRecipeStep.Pause || steps[i] > AdminRecipeStep.MarkTestEnd)
                    return EnvironmentReject(AdminWorkbenchCode.Invalid, "Unsupported recipe step.");
            }
            return new AdminWorkbenchPrepared(new AdminWorkbenchReply(AdminWorkbenchCode.Prepared,
                "LAB recipe: " + string.Join(" > ", steps) + ". Stops at first failure; completed steps are not undone."),
                new AdminRecipePlan { PauseRevision = _pauseRevision, Paused = _paused, Steps = steps });
        }

        private AdminWorkbenchReply AdminApplyRecipe(WorldClientSession session, AdminWorkbenchRequest req, object state)
        {
            if (!(state is AdminRecipePlan plan) || !CanEditEnvironment || plan.PauseRevision != _pauseRevision || plan.Paused != _paused)
                return new AdminWorkbenchReply(AdminWorkbenchCode.Conflict, "Pause or world state changed; request a new recipe preview.");
            int complete = 0;
            foreach (var step in plan.Steps)
            {
                if (!CanEditEnvironment) return RecipeFailure(complete, plan.Steps.Length, step, "world stopped");
                try
                {
                    switch (step)
                    {
                        case AdminRecipeStep.Pause:
                        case AdminRecipeStep.Resume:
                            bool target = step == AdminRecipeStep.Pause;
                            Action publish;
                            lock (WalTx.SyncRoot)
                                publish = ApplyWorldPausedChangeLocked(target);
                            publish?.Invoke();
                            if (_paused != target)
                                return RecipeFailure(complete, plan.Steps.Length, step, "state changed during publish");
                            break;
                        case AdminRecipeStep.AssertPaused:
                        case AdminRecipeStep.AssertRunning:
                            if (_paused != (step == AdminRecipeStep.AssertPaused))
                                return RecipeFailure(complete, plan.Steps.Length, step, "assertion false");
                            break;
                        case AdminRecipeStep.MarkReproduction:
                            RecordAdminDiagnosticMark(AdminDiagnosticMarkKind.Reproduction); break;
                        case AdminRecipeStep.MarkTestStart:
                            RecordAdminDiagnosticMark(AdminDiagnosticMarkKind.TestStart); break;
                        case AdminRecipeStep.MarkTestEnd:
                            RecordAdminDiagnosticMark(AdminDiagnosticMarkKind.TestEnd); break;
                        default:
                            return RecipeFailure(complete, plan.Steps.Length, step, "unknown step");
                    }
                    complete++;
                }
                catch (Exception)
                {
                    return new AdminWorkbenchReply(AdminWorkbenchCode.Partial, "Completed " + complete + " of " + plan.Steps.Length +
                        " steps; current step " + step + " has unknown outcome. Later steps skipped; no automatic rollback.");
                }
            }
            return new AdminWorkbenchReply(AdminWorkbenchCode.Applied, "Completed " + complete + " of " + plan.Steps.Length + " steps.");
        }

        private static AdminWorkbenchReply RecipeFailure(int completed, int total, AdminRecipeStep step, string reason) =>
            new AdminWorkbenchReply(completed == 0 ? AdminWorkbenchCode.Failed : AdminWorkbenchCode.Partial,
                "Completed " + completed + " of " + total + " steps. " + step + ": " + reason + ". Later steps skipped; no rollback.");
    }
}