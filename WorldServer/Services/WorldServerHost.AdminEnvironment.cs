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
            registry.AddWrite("env.pause", false, AdminPreparePause, AdminApplyPause);
            registry.AddWrite("env.calendar", false, AdminPrepareCalendar, AdminApplyCalendar);
            registry.AddWrite("env.storm", false, AdminPrepareStorm, AdminApplyStorm, AdminStormStatus);
            registry.AddRead("diag.snapshot", AdminReadDiagnostic);
            registry.AddWrite("diag.mark", false, AdminPrepareDiagnosticMark, AdminApplyDiagnosticMark);
        }

        private static bool NoEnvironmentPayload(AdminWorkbenchRequest req) => req.Payload == null || req.Payload.Length == 0;
        private static AdminWorkbenchPrepared EnvironmentReject(AdminWorkbenchCode code, string message) =>
            new AdminWorkbenchPrepared(new AdminWorkbenchReply(code, message));

        private bool CanEditEnvironment => !_disposed && !PreparingStop && !RequiresStorageRecovery &&
            _finalDrainPhase == FinalDrainPhase.NotStarted && !Wal.HasOpenFrame;

        private AdminWorkbenchReply AdminReadEnvironment(WorldClientSession session, AdminWorkbenchRequest req)
        {
            if (!NoEnvironmentPayload(req)) return new AdminWorkbenchReply(AdminWorkbenchCode.Invalid, "No payload expected.");
            return EnvironmentReply(session, AdminWorkbenchCode.Ok,
                "Pause stops world time; networking, timers for connections, and checkpoints continue. Wind/waves and single-step are not supported.");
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
            if (!(state is AdminPausePlan plan) || !CanEditEnvironment || plan.Source != _paused || plan.Revision != _pauseRevision)
                return new AdminWorkbenchReply(AdminWorkbenchCode.Conflict, "Pause state changed; request a fresh preview.");
            // Reuse the same revision and authoritative publication as the legacy pause command.
            var publish = ApplyWorldPausedChangeLocked(plan.Target);
            publish?.Invoke();
            return EnvironmentReply(session, AdminWorkbenchCode.Applied, _paused ? "World time paused." : "World time resumed.");
        }

        private sealed class AdminCalendarPlan
        {
            internal int SourceDay, TargetDay;
            internal float SourceHour, TargetHour;
            internal uint PauseRevision;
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
                    TargetDay = day, TargetHour = hour, PauseRevision = _pauseRevision });
        }

        private AdminWorkbenchReply AdminApplyCalendar(WorldClientSession session, AdminWorkbenchRequest req, object state)
        {
            if (!(state is AdminCalendarPlan plan) || !CanEditEnvironment || !_paused || _serverSleepWarpActive ||
                plan.PauseRevision != _pauseRevision || plan.SourceDay != Database.GameDay ||
                plan.SourceHour != Database.TimeOfDay || !CanEditCalendarDay(plan.TargetDay))
                return new AdminWorkbenchReply(AdminWorkbenchCode.Conflict, "Calendar or pause state changed; request a fresh preview.");
            // The same calendar reducer as the established debug-time path.
            ApplyAdminCalendarChange(plan.TargetDay, plan.TargetHour, publishDayChange: true);
            return EnvironmentReply(session, AdminWorkbenchCode.Applied,
                "Calendar changed. The new clock is authoritative; durable publication follows normal checkpoint rules.");
        }

        private void ApplyAdminCalendarChange(int day, float hour, bool publishDayChange)
        {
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
                if (previous != day && Events != null && Events.HasSubscribers<SailwindCoop.Server.Contracts.WorldDayChangedEvent>())
                    Events.Publish(new SailwindCoop.Server.Contracts.WorldDayChangedEvent
                    { PreviousDay = previous, NewDay = day, TimeOfDay = hour });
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
            if (session == null || session.Stage != PeerJoinStage.Playing || !IsFinite(session.Routing.RealPos) ||
                !Clusterer.CurrentBubbles.TryGetValue(session.Routing.BubbleId, out ActiveBubble bubble) ||
                bubble == null || bubble.BubbleEpoch != session.Routing.BubbleEpoch ||
                !bubble.MemberNetIds.Contains(session.NetId) ||
                !_sessionsByNetId.TryGetValue(bubble.LeaderNetId, out WorldClientSession leader) ||
                leader == null || leader.Stage != PeerJoinStage.Playing ||
                leader.Routing.BubbleId != bubble.BubbleId || leader.Routing.BubbleEpoch != bubble.BubbleEpoch) return false;
            plan = new AdminStormPlan { Bubble = bubble.BubbleId, Epoch = bubble.BubbleEpoch, Leader = bubble.LeaderNetId,
                LeaderSession = leader.SessionId, Position = session.Routing.RealPos };
            return true;
        }

        private AdminWorkbenchPrepared AdminPrepareStorm(WorldClientSession session, AdminWorkbenchRequest req)
        {
            if (!NoEnvironmentPayload(req)) return EnvironmentReject(AdminWorkbenchCode.Invalid, "No position payload expected; use your current position.");
            if (!CanEditEnvironment || !TryStormScope(session, out var plan))
                return EnvironmentReject(AdminWorkbenchCode.Conflict, "No current Unity leader for your bubble.");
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
            SendAdminStormRequest(plan.LeaderSession, plan.Position);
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
            if (_adminDiagnosticMarks.Count >= AdminEnvironmentWire.MaxMarks) _adminDiagnosticMarks.Dequeue();
            var mark = new AdminDiagnosticMark(++_adminDiagnosticMarkSequence, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), Database.ServerTick, kind);
            _adminDiagnosticMarks.Enqueue(mark);
            return new AdminWorkbenchReply(AdminWorkbenchCode.Applied,
                "Diagnostic mark #" + mark.Sequence + " (" + kind + ") recorded for this run.");
        }
    }
}
