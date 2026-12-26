using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    internal sealed partial class GameMenuUI
    {
        private AdminEnvironmentState _adminEnv;
        private AdminDiagnosticSnapshot _adminDiag;
        private AdminWorkbenchRequest _adminEnvPending;
        private AdminWorkbenchReply _adminEnvPreview;
        private AdminWorkbenchRequest _adminEnvReceipt;
        private string _adminEnvMessage;
        private float _adminEnvSentAt, _adminDiagReceivedAt;
        private Guid _adminDiagRun;
        private int _adminDiagPage;
        private bool _adminDiagMarks, _adminDiagChooseMark;
        private int _adminDiagMarkPage;

        partial void RegisterAdminEnvironmentPages(List<AdminPage> pages)
        {
            pages.Add(new AdminPage("World conditions", "env.status", BuildAdminEnvironment,
                ResetAdminEnvironment, () => QueryAdminEnvironment("env.status"), BackAdminEnvironment));
            pages.Add(new AdminPage("Diagnostics", "diag.snapshot", BuildAdminDiagnostics,
                ResetAdminEnvironment, () => QueryAdminEnvironment("diag.snapshot"), BackAdminEnvironment));
            pages.Add(new AdminPage("LAB recipes", "diag.recipe", BuildAdminRecipes, ResetAdminEnvironment, back: BackAdminEnvironment));
        }

        private void ResetAdminEnvironment()
        {
            _adminEnv = null; _adminDiag = null; _adminEnvPending = null; _adminEnvPreview = null; _adminEnvReceipt = null;
            _adminEnvMessage = ""; _adminDiagRun = Guid.Empty; _adminDiagPage = 0; _adminDiagMarkPage = 0; _adminDiagMarks = false; _adminDiagChooseMark = false;
        }

        private bool BackAdminEnvironment()
        {
            if (_adminEnvPreview != null)
            { _adminEnvPreview = null; _adminEnvReceipt = null; _adminEnvMessage = "Preview discarded."; return true; }
            if (_adminDiagMarks || _adminDiagChooseMark)
            { _adminDiagMarks = _adminDiagChooseMark = false; _adminDiagPage = 0; return true; }
            if (_adminEnvMessage?.Length > 0) { _adminEnvMessage = ""; return true; }
            return false;
        }

        private bool SendAdminEnvironment(AdminWorkbenchRequest req)
        {
            var client = _coop.Dedicated?.AdminWorkbench;
            if (client?.Grant == null || _adminEnvPending != null || !client.HasAction(req.ActionId)) return false;
            req.RequestId = Guid.NewGuid();
            req.RunId = client.Grant.RunId;
            if (!client.Send(req)) { _adminEnvMessage = "Request could not be sent."; return false; }
            _adminEnvPending = req; _adminEnvSentAt = Time.unscaledTime; _adminEnvMessage = "";
            return true;
        }

        private void QueryAdminEnvironment(string action)
        {
            _adminEnvPreview = null;
            SendAdminEnvironment(new AdminWorkbenchRequest { ActionId = action, Phase = AdminWorkbenchPhase.Query });
        }

        private void PrepareAdminEnvironment(string action, byte[] payload = null)
        {
            _adminEnvPreview = null; _adminEnvReceipt = null;
            SendAdminEnvironment(new AdminWorkbenchRequest { ActionId = action, Phase = AdminWorkbenchPhase.Prepare,
                OperationId = Guid.NewGuid(), Payload = payload ?? Array.Empty<byte>() });
            Refresh();
        }

        private void ApplyAdminEnvironment()
        {
            var preview = _adminEnvPreview;
            if (preview == null) return;
            _adminEnvPreview = null;
            var req = new AdminWorkbenchRequest { ActionId = preview.ActionId, Phase = AdminWorkbenchPhase.Apply,
                OperationId = preview.OperationId, PreviewId = preview.PreviewId };
            if (SendAdminEnvironment(req)) _adminEnvReceipt = req;
            Refresh();
        }

        private void CheckAdminEnvironmentReceipt()
        {
            var receipt = _adminEnvReceipt;
            if (receipt == null) return;
            SendAdminEnvironment(new AdminWorkbenchRequest { ActionId = receipt.ActionId, Phase = AdminWorkbenchPhase.Status,
                OperationId = receipt.OperationId });
            Refresh();
        }

        private void PollAdminEnvironment()
        {
            var req = _adminEnvPending;
            if (req == null) return;
            if (!_coop.Dedicated.AdminWorkbench.TryTake(req.RequestId, out var reply))
            {
                if (Time.unscaledTime - _adminEnvSentAt > 10f)
                {
                    _adminEnvPending = null;
                    _adminEnvMessage = req.Phase == AdminWorkbenchPhase.Apply || req.Phase == AdminWorkbenchPhase.Status
                        ? "Outcome unknown. Check receipt; do not repeat." : "Request timed out. Nothing was confirmed.";
                }
                return;
            }
            _adminEnvPending = null;
            if (reply.ActionId != req.ActionId || reply.RunId != req.RunId || reply.OperationId != req.OperationId)
            { _adminEnvMessage = "Mismatched reply. Inspect state before retrying."; return; }
            if (AdminEnvironmentWire.TryReadEnvironment(reply.Payload, out var env)) _adminEnv = env;
            if (reply.ActionId == "diag.snapshot" && AdminEnvironmentWire.TryReadDiagnostic(reply.Payload, out var diag))
            { _adminDiag = diag; _adminDiagRun = reply.RunId; _adminDiagReceivedAt = Time.unscaledTime; }
            if (reply.Code == AdminWorkbenchCode.Prepared && req.Phase == AdminWorkbenchPhase.Prepare && reply.PreviewId != Guid.Empty)
            { _adminEnvPreview = reply; return; }
            if (req.Phase != AdminWorkbenchPhase.Query || reply.Code != AdminWorkbenchCode.Ok)
                _adminEnvMessage = reply.Code + ": " + reply.Message;
            if (req.Phase == AdminWorkbenchPhase.Apply || req.Phase == AdminWorkbenchPhase.Status)
            {
                if (reply.Code != AdminWorkbenchCode.Pending && reply.Code != AdminWorkbenchCode.Unknown) _adminEnvReceipt = null;
            }
        }

        private string EnvironmentBlockingRows(List<Entry> rows, out Entry primary)
        {
            primary = default;
            PollAdminEnvironment();
            if (_adminEnvPending != null) return "Waiting for server...";
            if (_adminEnvPreview != null)
            {
                rows.Add(new Entry("Cancel", () => { _adminEnvPreview = null; Refresh(); }));
                primary = AdminEntry("Confirm", _adminEnvPreview.ActionId, ApplyAdminEnvironment);
                return _adminEnvPreview.Message;
            }
            if (!string.IsNullOrEmpty(_adminEnvMessage))
            {
                if (_adminEnvReceipt != null)
                    rows.Add(AdminEntry("Check receipt", _adminEnvReceipt.ActionId, CheckAdminEnvironmentReceipt));
                rows.Add(new Entry("Close message", () => { _adminEnvMessage = ""; Refresh(); }));
                return _adminEnvMessage;
            }
            return null;
        }

        private string BuildAdminEnvironment(List<Entry> rows, out Entry primary)
        {
            string blocking = EnvironmentBlockingRows(rows, out primary);
            if (blocking != null) return blocking;
            var state = _adminEnv;
            if (AdminTypedText != null) return "Enter target day and hour (e.g. 4 12.5)\n" + AdminTypedText + "\nEnter to prepare; Esc to cancel.";
            if (state == null)
            {
                rows.Add(AdminEntry("Read conditions", "env.status", () => QueryAdminEnvironment("env.status")));
                return "World conditions unavailable.";
            }
            rows.Add(AdminEntry("Refresh", "env.status", () => QueryAdminEnvironment("env.status")));
            rows.Add(AdminEntry(state.Paused ? "Resume world time" : "Pause world time", "env.pause",
                () => PrepareAdminEnvironment("env.pause", new byte[] { state.Paused ? (byte)0 : (byte)1 })));
            rows.Add(AdminEntry("Advance calendar", "env.calendar", () => BeginAdminTyping(
                state.Day.ToString(CultureInfo.InvariantCulture) + " " + state.Hour.ToString("0.##", CultureInfo.InvariantCulture), EnterAdminCalendar, 32),
                state.Paused && !state.SleepWarp));
            rows.Add(AdminEntry("Request native storm", "env.storm", () => PrepareAdminEnvironment("env.storm"), state.StormAvailable));
            return "Day " + state.Day + " | " + state.Hour.ToString("0.00", CultureInfo.InvariantCulture) + "h | " +
                (state.Paused ? "Paused" : "Running") + "\n" +
                (state.StormAvailable ? "Storm bubble #" + state.BubbleId : "No storm leader") +
                "\nWind/waves & single-step unsupported.";
        }

        private void EnterAdminCalendar(string value)
        {
            string[] parts = value.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 2 || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int day) ||
                !float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float hour) ||
                !AdminEnvironmentWire.TryCalendar(AdminEnvironmentWire.Calendar(day, hour), out _, out _))
            { _adminEnvMessage = "Use day and hour, for example 4 12.5."; return; }
            PrepareAdminEnvironment("env.calendar", AdminEnvironmentWire.Calendar(day, hour));
        }

        private string BuildAdminDiagnostics(List<Entry> rows, out Entry primary)
        {
            string blocking = EnvironmentBlockingRows(rows, out primary);
            if (blocking != null) return blocking;
            if (_adminDiagChooseMark)
            {
                var marks = new List<Entry>();
                for (int i = 1; i <= (int)AdminDiagnosticMarkKind.TestEnd; i++)
                {
                    var kind = (AdminDiagnosticMarkKind)i;
                    marks.Add(AdminEntry(kind.ToString(), "diag.mark", () => PrepareAdminEnvironment("diag.mark", new[] { (byte)kind })));
                }
                PaginateEntries(marks, rows, ref _adminDiagMarkPage, delta => { _adminDiagMarkPage += delta; Refresh(); });
                return "Choose a run-local diagnostic mark.\nNo free text or world change.";
            }
            var data = _adminDiag;
            if (data == null)
            {
                rows.Add(AdminEntry("Read server sample", "diag.snapshot", () => QueryAdminEnvironment("diag.snapshot")));
                return "Server sample unavailable.";
            }
            if (_adminDiagMarks)
            {
                var marks = new List<Entry>();
                for (int i = data.Marks.Count - 1; i >= 0; i--)
                    marks.Add(new Entry("#" + data.Marks[i].Sequence + " " + data.Marks[i].Kind +
                        " | tick " + data.Marks[i].Tick, null, false));
                PaginateEntries(marks, rows, ref _adminDiagPage, delta => { _adminDiagPage += delta; Refresh(); });
                return "Latest " + data.Marks.Count + " run-local marks.\nRefresh sample to update.";
            }
            rows.Add(AdminEntry("Refresh sample", "diag.snapshot", () => QueryAdminEnvironment("diag.snapshot")));
            rows.Add(AdminEntry("View recent marks", "diag.snapshot", () => { _adminDiagMarks = true; _adminDiagPage = 0; Refresh(); }));
            rows.Add(AdminEntry("Add diagnostic mark", "diag.mark", () => { _adminDiagChooseMark = true; _adminDiagMarkPage = 0; Refresh(); }));
            rows.Add(AdminEntry("Copy redacted report", "diag.snapshot", () =>
            {
                GUIUtility.systemCopyBuffer = DiagnosticReport(data, _adminDiagRun);
                _adminEnvMessage = "Redacted report copied.";
                Refresh();
            }));
            string ms(double n) => n.ToString("0.0", CultureInfo.InvariantCulture);
            return data.Playing + " playing / " + data.Connected + " | " + data.Bubbles + " bubbles\n" +
                "Tick p95 " + (data.TickSamples > 0 ? ms(data.TickP95Ms) + "ms" : "unmeasured") +
                "; queue " + data.CatchUpMessages + "\n" + "Sample received " +
                Math.Max(0, (int)(Time.unscaledTime - _adminDiagReceivedAt)) + "s ago.";
        }

        private string BuildAdminRecipes(List<Entry> rows, out Entry primary)
        {
            string blocking = EnvironmentBlockingRows(rows, out primary);
            if (blocking != null) return blocking;
            void Prepare(params AdminRecipeStep[] steps)
            {
                var payload = new byte[steps.Length];
                for (int i = 0; i < steps.Length; i++) payload[i] = (byte)steps[i];
                PrepareAdminEnvironment("diag.recipe", payload);
            }
            rows.Add(AdminEntry("Pause & mark test start", "diag.recipe", () =>
                Prepare(AdminRecipeStep.Pause, AdminRecipeStep.AssertPaused, AdminRecipeStep.MarkTestStart)));
            rows.Add(AdminEntry("Mark reproduction (paused)", "diag.recipe", () =>
                Prepare(AdminRecipeStep.AssertPaused, AdminRecipeStep.MarkReproduction)));
            rows.Add(AdminEntry("Mark test end & resume", "diag.recipe", () =>
                Prepare(AdminRecipeStep.MarkTestEnd, AdminRecipeStep.Resume, AdminRecipeStep.AssertRunning)));
            return "Only fixed LAB steps are supported.\nStops at first failure; no rollback.\nNo physics step or arbitrary script.";
        }
        private static string DiagnosticReport(AdminDiagnosticSnapshot data, Guid run)
        {
            var b = new StringBuilder();
            b.AppendLine("SailwindCoop redacted administrator diagnostics v1");
            b.AppendLine("Protocol: " + Protocol.Version + " / Run: " + run.ToString("N"));
            b.AppendLine("Server sample UTC ms: " + data.CapturedUtcMs + " / World tick: " + data.Tick);
            b.AppendLine("Players: " + data.Playing + " / connected " + data.Connected + " / bubbles " + data.Bubbles);
            b.AppendLine("Checkpoint generation: " + data.Checkpoint);
            b.AppendLine("Tick samples: " + data.TickSamples + " (0 = unavailable)");
            b.AppendLine("Tick p95/p99 ms: " + data.TickP95Ms.ToString("R", CultureInfo.InvariantCulture) +
                " / " + data.TickP99Ms.ToString("R", CultureInfo.InvariantCulture));
            b.AppendLine("Max server poll gap ms: " + (data.TickSamples == 0 ? "unmeasured" : data.PollGapMaxMs.ToString("R", CultureInfo.InvariantCulture)));
            b.AppendLine("Max checkpoint blocked ms: " + data.CheckpointBlockedMaxMs.ToString("R", CultureInfo.InvariantCulture));
            b.AppendLine("Join samples: " + data.JoinSamples + " / p95 ms " + (data.JoinSamples == 0 ? "unmeasured" : data.JoinP95Ms.ToString("R", CultureInfo.InvariantCulture)));
            b.AppendLine("Catch-up queue messages: " + data.CatchUpMessages);
            foreach (var mark in data.Marks) b.AppendLine("Mark " + mark.Sequence + " / " + mark.Kind + " / UTC ms " + mark.UtcMs + " / tick " + mark.Tick);
            b.AppendLine("No peer identity, network address, chat, user data or client FPS/physics included. Marks are run-local.");
            return b.ToString();
        }
    }
}
