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
        private AdminWeatherSnapshot _adminWeather;
        private float _adminWeatherAt;
        private Guid _adminWeatherRun;
        private AdminWeatherScope _adminWeatherQueryScope,_adminWeatherIntentScope;
        private bool _adminWeatherScopeChanged;
        private AdminDiagnosticSnapshot _adminDiag;
        private AdminWorkbenchRequest _adminEnvPending;
        private AdminWorkbenchReply _adminEnvPreview;
        private readonly AdminEnvironmentReceiptBook _adminEnvReceipts = new AdminEnvironmentReceiptBook();
        private AdminEnvironmentReceiptBook.Scope _adminEnvPendingScope;
        private bool _adminEnvReceiptReview, _adminEnvFenceBroken;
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
            pages.Add(new AdminPage("Weather", AdminWeatherWire.Read, BuildAdminWeather,
                ResetAdminEnvironment, () => QueryAdminEnvironment(AdminWeatherWire.Read), BackAdminEnvironment));
            pages.Add(new AdminPage("Diagnostics", "diag.snapshot", BuildAdminDiagnostics,
                ResetAdminEnvironment, () => QueryAdminEnvironment("diag.snapshot"), BackAdminEnvironment));
            pages.Add(new AdminPage("LAB recipes", "diag.recipe", BuildAdminRecipes, ResetAdminEnvironment, back: BackAdminEnvironment));
        }

        private AdminEnvironmentReceiptBook.Scope AdminEnvironmentScope()
        {
            var session = _coop.Dedicated;
            return session == null ? default : new AdminEnvironmentReceiptBook.Scope(session.AdminReceiptScopeKey);
        }

        private AdminEnvironmentReceiptBook.Receipt CurrentAdminEnvironmentReceipt() => _adminEnvReceipts.Get(AdminEnvironmentScope());

        private void ResetAdminEnvironment()
        {
            // The preview and pending transport request belong to this particular native UI visit.
            // A submitted Apply may already have changed the world; its opaque operation/run and
            // outcome are retained in the process-local world/actor receipt book.
            _adminEnv = null; _adminWeather = null; _adminDiag = null; _adminEnvPending = null; _adminEnvPreview = null;
            _adminEnvPendingScope = default; _adminEnvReceiptReview = false;
            _adminWeatherQueryScope=_adminWeatherIntentScope=default; _adminWeatherScopeChanged=false; _adminWeatherRun=Guid.Empty;
            _adminEnvMessage = ""; _adminDiagRun = Guid.Empty; _adminDiagPage = 0; _adminDiagMarkPage = 0; _adminDiagMarks = false; _adminDiagChooseMark = false;
        }

        private bool BackAdminEnvironment()
        {
            if (_adminEnvReceiptReview)
            {
                _adminEnvReceiptReview = false;
                if (_adminEnvPending?.Phase == AdminWorkbenchPhase.Query)
                { _adminEnvPending = null; _adminEnvPendingScope = default; }
                _adminEnvMessage = "";
                return true;
            }
            if (_adminEnvPreview != null)
            { _adminEnvPreview = null; _adminEnvMessage = "Preview discarded."; return true; }
            // Back may leave the page (even during Apply), but never dismisses a receipt.
            if (CurrentAdminEnvironmentReceipt() != null) return false;
            if (_adminDiagMarks || _adminDiagChooseMark)
            { _adminDiagMarks = _adminDiagChooseMark = false; _adminDiagPage = 0; return true; }
            if (_adminEnvMessage?.Length > 0) { _adminEnvMessage = ""; return true; }
            return false;
        }

        private bool SendAdminEnvironment(AdminWorkbenchRequest req)
        {
            var client = _coop.Dedicated?.AdminWorkbench;
            var grant = client?.Grant;
            var scope = AdminEnvironmentScope();
            if (grant == null || !scope.Valid || _adminEnvPending != null || !client.HasAction(req.ActionId)) return false;
            var receipt = _adminEnvReceipts.Get(scope);
            bool mutating = req.Phase == AdminWorkbenchPhase.Prepare || req.Phase == AdminWorkbenchPhase.Apply;
            if (mutating && (_adminEnvFenceBroken || !_adminEnvReceipts.CanSubmit(scope))) return false;
            if (req.Phase == AdminWorkbenchPhase.Status &&
                (receipt == null || !receipt.Matches(req.RunId, req.OperationId, req.ActionId))) return false;
            if (req.RunId == Guid.Empty) req.RunId = grant.RunId;
            if (req.Phase == AdminWorkbenchPhase.Prepare && req.OperationId == Guid.Empty)
                req.OperationId = AdminWorkbenchWire.NewOperationId(req.RunId);
            if (req.Phase != AdminWorkbenchPhase.Status && req.RunId != grant.RunId) return false;
            if (req.Phase == AdminWorkbenchPhase.Apply && (req.RunId == Guid.Empty || req.OperationId == Guid.Empty ||
                req.PreviewId == Guid.Empty || string.IsNullOrEmpty(req.ActionId))) return false;
            req.RequestId = Guid.NewGuid();
            if (!client.Send(req)) { _adminEnvMessage = "Request could not be sent."; return false; }
            _adminEnvPending = req; _adminEnvPendingScope = scope; _adminEnvSentAt = Time.unscaledTime; _adminEnvMessage = "";
            return true;
        }

        private void QueryAdminEnvironment(string action)
        {
            // Opening a different A5 page must show an unresolved receipt first.
            if (CurrentAdminEnvironmentReceipt() != null && !_adminEnvReceiptReview) return;
            // In the review page, a failed refresh must not masquerade as a fresh sample.
            if (action == AdminWeatherWire.Read)
            {
                _adminWeather=null; _adminWeatherScopeChanged=false;
                _adminWeatherQueryScope=CurrentWeatherScope();
            }
            if (_adminEnvReceiptReview)
            {
                if (action == "env.status") _adminEnv = null;
                else if (action == "diag.snapshot") _adminDiag = null;
            }
            _adminEnvPreview = null;
            if (!SendAdminEnvironment(new AdminWorkbenchRequest { ActionId = action, Phase = AdminWorkbenchPhase.Query }))
                _adminEnvMessage = "Read unavailable. Inspect the world or check access.";
        }

        private AdminWeatherScope CurrentWeatherScope()
        {
            var a=_coop.Authority; var s=_coop.Dedicated;
            return s!=null && s.HasPublishedWorldSession && s.IsConnected && a?.HasBubbleAssignment==true ?
                new AdminWeatherScope(a.ActiveBubbleId,a.ActiveBubbleEpoch,a.LeaderNetId) : default;
        }

        private bool WeatherScopeMatches(AdminWeatherScope scope) =>
            scope.Valid && scope.Equals(CurrentWeatherScope());

        private bool WeatherCanPrepare(AdminWeatherSnapshot report) =>
            report!=null && ReferenceEquals(report,_adminWeather) && WeatherScopeMatches(report.Scope) &&
            _adminWeatherRun==_coop.Dedicated?.AdminWorkbench.Grant?.RunId && report.VerifiedStormAvailable && AdminWeatherScope.Fresh(report.EnvironmentAgeMs,_adminWeatherAt,Time.unscaledTime);

        private void PrepareAdminWeather(AdminWeatherSnapshot report,string action,byte preset=0)
        {
            // A native click can execute after the page was rendered. Recheck
            // the actual grant as well as the report the operator saw.
            if(!WeatherCanPrepare(report))
            {
                _adminWeatherScopeChanged=report!=null && !WeatherScopeMatches(report.Scope);
                _adminEnvMessage=_adminWeatherScopeChanged?"Weather scope changed, refresh.":"Weather report no longer fresh; refresh.";
                Refresh(); return;
            }
            _adminWeatherIntentScope=report.Scope;
            PrepareAdminEnvironment(action,AdminWeatherWire.Intent(report.Scope,preset));
        }

        private void PrepareAdminEnvironment(string action, byte[] payload = null)
        {
            if(AdminWeatherWire.IsNativeAction(action) && !WeatherScopeMatches(_adminWeatherIntentScope))
            { _adminEnvMessage="Weather scope changed, refresh."; Refresh(); return; }
            var scope = AdminEnvironmentScope();
            if (_adminEnvFenceBroken || !_adminEnvReceipts.CanSubmit(scope))
            {
                _adminEnvMessage = !scope.Valid ? "No authenticated world identity." : CurrentAdminEnvironmentReceipt() != null
                    ? "Resolve the previous operation before preparing another one."
                    : "Receipt limit reached. Resolve outstanding receipts in their worlds.";
                Refresh();
                return;
            }
            _adminEnvPreview = null;
            SendAdminEnvironment(new AdminWorkbenchRequest { ActionId = action, Phase = AdminWorkbenchPhase.Prepare,
                Payload = payload ?? Array.Empty<byte>() });
            Refresh();
        }

        private void ApplyAdminEnvironment()
        {
            var preview = _adminEnvPreview;
            var scope = AdminEnvironmentScope();
            if (preview == null || _adminEnvFenceBroken || !_adminEnvReceipts.CanSubmit(scope)) return;
            _adminEnvPreview = null;
            if(AdminWeatherWire.IsNativeAction(preview.ActionId) && !WeatherScopeMatches(_adminWeatherIntentScope))
            { _adminEnvMessage="Weather scope changed, refresh."; Refresh(); return; }
            var req = new AdminWorkbenchRequest { ActionId = preview.ActionId, Phase = AdminWorkbenchPhase.Apply,
                OperationId = preview.OperationId, RunId = preview.RunId, PreviewId = preview.PreviewId };
            if (SendAdminEnvironment(req))
            {
                // Both calls occur on Unity's main thread with the same already validated scope.
                // A failed receipt admission must fail closed even if Apply reached the wire.
                if (!_adminEnvReceipts.RecordSent(scope, req.RunId, req.OperationId, req.ActionId,
                    _adminWeatherIntentScope,req.PreviewId,_adminEnvSentAt))
                {
                    _adminEnvFenceBroken = true;
                    _adminEnvMessage = "Submitted operation could not be tracked. Inspect the world before restarting.";
                }
            }
            Refresh();
        }

        private void CheckAdminEnvironmentReceipt()
        {
            var receipt = CurrentAdminEnvironmentReceipt();
            if (receipt == null) return;
            // Status for an old run is a deliberate server-supported lookup; never substitute
            // the new grant's run or create a fresh operation ID to recover a missing result.
            if (!SendAdminEnvironment(new AdminWorkbenchRequest { ActionId = receipt.ActionId, Phase = AdminWorkbenchPhase.Status,
                OperationId = receipt.OperationId, RunId = receipt.RunId }))
                _adminEnvMessage = "Receipt lookup unavailable. Inspect the actual world.";
            Refresh();
        }

        private void PollAdminEnvironment()
        {
            var req = _adminEnvPending;
            var scope = _adminEnvPendingScope;
            if (req == null) return;
            if (!scope.Equals(AdminEnvironmentScope()))
            { _adminEnvPending = null; _adminEnvPendingScope = default; return; }
            var client = _coop.Dedicated.AdminWorkbench;
            if (!client.TryTake(req.RequestId, out var reply))
            {
                if (Time.unscaledTime - _adminEnvSentAt > 12f)
                {
                    _adminEnvPending = null; _adminEnvPendingScope = default;
                    bool submitted = req.Phase == AdminWorkbenchPhase.Apply || req.Phase == AdminWorkbenchPhase.Status;
                    _adminEnvMessage = submitted
                        ? "Outcome unknown. Check original receipt; do not repeat." : "Request timed out. Nothing was confirmed.";
                    if (req.Phase == AdminWorkbenchPhase.Apply)
                        _adminEnvReceipts.RecordOutcome(scope, req.RunId, req.OperationId, req.ActionId, _adminEnvMessage,reply);
                }
                return;
            }
            _adminEnvPending = null; _adminEnvPendingScope = default;
            // Status responses report the current run even when the request names an older run;
            // A0's authenticated correlation also checks the request/action/operation.
            Guid expectedRun = req.Phase == AdminWorkbenchPhase.Status ? client.Grant?.RunId ?? Guid.Empty : req.RunId;
            if (reply.RequestId != req.RequestId || reply.ActionId != req.ActionId || reply.RunId != expectedRun ||
                reply.OperationId != req.OperationId)
            { _adminEnvMessage = "Mismatched reply. Inspect state before retrying."; return; }
            if (AdminEnvironmentWire.TryReadEnvironment(reply.Payload, out var env)) _adminEnv = env;
            if (reply.ActionId == AdminWeatherWire.Read)
            {
                _adminWeather=null;
                if(reply.Code==AdminWorkbenchCode.Ok && AdminWeatherWire.TryDecode(reply.Payload,out var weather))
                {
                    if(weather.Scope.Equals(_adminWeatherQueryScope) && weather.Scope.Equals(CurrentWeatherScope()))
                    { _adminWeather=weather; _adminWeatherAt=_adminEnvSentAt; _adminWeatherRun=reply.RunId; _adminWeatherScopeChanged=false; }
                    else _adminWeatherScopeChanged=true;
                }
            }
            if (reply.ActionId == "diag.snapshot" && AdminEnvironmentWire.TryReadDiagnostic(reply.Payload, out var diag))
            { _adminDiag = diag; _adminDiagRun = reply.RunId; _adminDiagReceivedAt = Time.unscaledTime; }
            if (reply.Code == AdminWorkbenchCode.Prepared && req.Phase == AdminWorkbenchPhase.Prepare && reply.PreviewId != Guid.Empty)
            {
                if(AdminWeatherWire.IsNativeAction(req.ActionId) && !WeatherScopeMatches(_adminWeatherIntentScope))
                { _adminEnvMessage="Weather scope changed, refresh."; _adminWeatherScopeChanged=true; return; }
                _adminEnvPreview = reply; return;
            }
            if (req.Phase != AdminWorkbenchPhase.Query || reply.Code != AdminWorkbenchCode.Ok)
                _adminEnvMessage = reply.Code + ": " + reply.Message;
            if (req.Phase == AdminWorkbenchPhase.Apply || req.Phase == AdminWorkbenchPhase.Status)
                _adminEnvReceipts.RecordOutcome(scope, req.RunId, req.OperationId, req.ActionId, _adminEnvMessage,reply);
        }

        private void ReviewAdminEnvironmentReceipt(AdminEnvironmentReceiptBook.Receipt receipt)
        {
            if (!ReferenceEquals(receipt, CurrentAdminEnvironmentReceipt())) return;
            _adminEnvReceiptReview = true;
            _adminEnv = null; _adminWeather = null; _adminDiag = null; _adminEnvMessage = "";
            QueryAdminEnvironment(receipt.ActionId == AdminWeatherWire.VerifiedStorm || receipt.ActionId == AdminWeatherWire.WindSeed ?
                AdminWeatherWire.Read : receipt.ActionId.StartsWith("diag.", StringComparison.Ordinal) ? "diag.snapshot" : "env.status");
            Refresh();
        }

        private void DismissAdminEnvironmentReceipt(AdminEnvironmentReceiptBook.Receipt receipt)
        {
            // This button exists only after the user enters the explicit review page.
            if (!_adminEnvReceiptReview || _adminEnvPending!=null ||
                !_adminEnvReceipts.Dismiss(AdminEnvironmentScope(),receipt,inspected:true,_adminWeather?.Observation??default,
                    CurrentWeatherScope(),_adminWeatherAt,Time.unscaledTime,_adminWeatherRun)) return;
            _adminEnvReceiptReview = false;
            _adminEnv = null; _adminWeather=null; _adminDiag = null; _adminEnvPreview = null;
            _adminEnvMessage = "Receipt dismissed after inspection. No world change was undone.";
            Refresh();
        }

        private string EnvironmentBlockingRows(List<Entry> rows, out Entry primary)
        {
            primary = default;
            PollAdminEnvironment();
            if(_adminWeather!=null && (!_adminWeather.Scope.Equals(CurrentWeatherScope()) ||
                _adminWeatherRun!=_coop.Dedicated?.AdminWorkbench.Grant?.RunId))
            { _adminWeather=null; _adminWeatherScopeChanged=true; }
            if (_adminEnvPending != null) return "Waiting for server...";
            var receipt = CurrentAdminEnvironmentReceipt();
            if (receipt != null)
            {
                if (_adminEnvReceiptReview)
                {
                    if(AdminWeatherWire.IsNativeAction(receipt.ActionId))
                        return ReviewNativeWeatherRows(rows,receipt,out primary);
                    rows.Add(AdminEntry("Read world conditions", "env.status", () => QueryAdminEnvironment("env.status")));
                    rows.Add(AdminEntry("Read weather", AdminWeatherWire.Read, () => QueryAdminEnvironment(AdminWeatherWire.Read)));
                    rows.Add(AdminEntry("Read diagnostic marks", "diag.snapshot", () => QueryAdminEnvironment("diag.snapshot")));
                    primary = new Entry("Verified: dismiss receipt", () => DismissAdminEnvironmentReceipt(receipt));
                    string condition = _adminEnv == null ? "" : "\nDay " + _adminEnv.Day + " | " +
                        _adminEnv.Hour.ToString("0.00", CultureInfo.InvariantCulture) + "h | " + (_adminEnv.Paused ? "Paused" : "Running");
                    string marks = _adminDiag == null ? "" : "\nMarks: " + _adminDiag.Marks.Count +
                        (_adminDiag.Marks.Count == 0 ? "" : ", last " + _adminDiag.Marks[_adminDiag.Marks.Count - 1].Kind);
                    string weather = _adminWeather == null ? "" :
                        (_adminWeather.StormAgeMs < 0 ? "" : "\nStorms last reported active: " + _adminWeather.ActiveStorms + "/" + _adminWeather.StormCount) +
                        (_adminWeather.EnvironmentAgeMs < 0 ? "" : "\nLast reported wind: " + _adminWeather.Wind.x.ToString("0.0", CultureInfo.InvariantCulture) + ", " +
                        _adminWeather.Wind.y.ToString("0.0", CultureInfo.InvariantCulture) + ", " + _adminWeather.Wind.z.ToString("0.0", CultureInfo.InvariantCulture));
                    return "Inspect the actual world before unlocking.\nDismissal does not undo the operation." + condition + marks + weather +
                        (receipt.ActionId == "env.storm" || receipt.ActionId == AdminWeatherWire.VerifiedStorm ?
                            "\nCheck the actual storm visually." : "") +
                        (string.IsNullOrEmpty(_adminEnvMessage) ? "" : "\n" + Clip(_adminEnvMessage, 78));
                }
                rows.Add(AdminEntry("Check original receipt", receipt.ActionId, CheckAdminEnvironmentReceipt));
                rows.Add(new Entry("Copy operation & run", () => GUIUtility.systemCopyBuffer =
                    receipt.ActionId + "\nOperation: " + receipt.OperationId.ToString("N") +
                    "\nOriginal run: " + receipt.RunId.ToString("N") + "\n" + receipt.Outcome));
                primary = new Entry("Review / dismiss...", () => ReviewAdminEnvironmentReceipt(receipt));
                return "Previous: " + receipt.ActionId + "\nDo not repeat until inspected.\n" + Clip(receipt.Outcome, 150) +
                    (string.IsNullOrEmpty(_adminEnvMessage) || _adminEnvMessage == receipt.Outcome ? "" : "\n" + Clip(_adminEnvMessage, 78));
            }
            if (_adminEnvFenceBroken)
                return "Environment writes disabled: a submitted receipt could not be tracked. Inspect before restarting.";
            if (_adminEnvPreview != null)
            {
                if(AdminWeatherWire.IsNativeAction(_adminEnvPreview.ActionId) && !WeatherScopeMatches(_adminWeatherIntentScope))
                {
                    _adminEnvPreview=null; _adminWeatherScopeChanged=true;
                    rows.Add(AdminEntry("Refresh weather",AdminWeatherWire.Read,()=>QueryAdminEnvironment(AdminWeatherWire.Read)));
                    return "Weather scope changed, refresh.";
                }
                rows.Add(new Entry("Cancel", () => { _adminEnvPreview = null; Refresh(); }));
                primary = AdminEntry("Confirm", _adminEnvPreview.ActionId, ApplyAdminEnvironment);
                return _adminEnvPreview.Message;
            }
            if (!string.IsNullOrEmpty(_adminEnvMessage))
            {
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
                "\nSee Weather for reports and qualified LAB actions.\nSingle-step unsupported.";
        }

        private string ReviewNativeWeatherRows(List<Entry> rows,AdminEnvironmentReceiptBook.Receipt receipt,out Entry primary)
        {
            primary=default;
            rows.Add(AdminEntry("Check original receipt",receipt.ActionId,CheckAdminEnvironmentReceipt));
            rows.Add(AdminEntry("Read weather",AdminWeatherWire.Read,()=>QueryAdminEnvironment(AdminWeatherWire.Read)));
            var current=CurrentWeatherScope();
            var original=receipt.WeatherScope;
            bool canDismiss=_adminEnvReceipts.CanDismiss(AdminEnvironmentScope(),receipt,_adminWeather?.Observation??default,
                current,_adminWeatherAt,Time.unscaledTime,_adminWeatherRun);
            if(canDismiss)primary=new Entry(receipt.DefinitiveWeatherOutcome?"Dismiss confirmed receipt":"Inspected: dismiss receipt",
                ()=>DismissAdminEnvironmentReceipt(receipt));
            string source="Original bubble #"+original.Bubble+" / epoch "+original.Epoch+" / leader #"+original.Leader;
            string detail;
            if(!original.Equals(current) || _adminWeather!=null && _adminWeatherRun!=receipt.RunId)
                detail="Scope or workbench run changed. Check original receipt.";
            else if(_adminWeather==null)detail=_adminWeatherScopeChanged?"Scope changed; refresh.":"No valid report; refresh.";
            else
            {
                bool storm=receipt.ActionId==AdminWeatherWire.VerifiedStorm;
                int age=storm?_adminWeather.StormAgeMs:_adminWeather.EnvironmentAgeMs;
                double seconds=age/1000d+Math.Max(0,Time.unscaledTime-_adminWeatherAt);
                detail=age<0?"No relevant sample; refresh.":(storm?
                    "Storms active "+_adminWeather.ActiveStorms+"/"+_adminWeather.StormCount :
                    "Wind "+_adminWeather.Wind.x.ToString("0.0",CultureInfo.InvariantCulture)+", "+
                    _adminWeather.Wind.y.ToString("0.0",CultureInfo.InvariantCulture)+", "+
                    _adminWeather.Wind.z.ToString("0.0",CultureInfo.InvariantCulture))+
                    " ("+seconds.ToString("0.0",CultureInfo.InvariantCulture)+"s old)";
                if(!canDismiss && age>=0)detail+="; stale or predates the operation.";
            }
            string instruction=receipt.DefinitiveWeatherOutcome?"Original operation has a definitive result.":
                canDismiss?"Inspect the report, then acknowledge. This does not confirm success.":
                    "Cannot dismiss without a fresh matching post-operation report.";
            return source+"\n"+detail+"\n"+instruction+"\n"+Clip(receipt.Outcome,100)+
                (string.IsNullOrEmpty(_adminEnvMessage)?"":"\n"+Clip(_adminEnvMessage,78));
        }

        private string BuildAdminWeather(List<Entry> rows, out Entry primary)
        {
            string blocking = EnvironmentBlockingRows(rows, out primary);
            if (blocking != null) return blocking;
            rows.Add(AdminEntry("Refresh weather", AdminWeatherWire.Read, () => QueryAdminEnvironment(AdminWeatherWire.Read)));
            var weather = _adminWeather;
            if (weather == null) return _adminWeatherScopeChanged?"Weather scope changed, refresh.":"Weather observation unavailable.";
            if (weather.Bubble == 0) return "No current bubble leader.";
            if (_coop.Dedicated?.AdminWorkbench?.HasAction(AdminWeatherWire.VerifiedStorm) == true)
                rows.Add(AdminEntry("Request native storm (LAB)", AdminWeatherWire.VerifiedStorm,
                    () => PrepareAdminWeather(weather,AdminWeatherWire.VerifiedStorm), WeatherCanPrepare(weather)));
            if (_coop.Dedicated?.AdminWorkbench?.HasAction(AdminWeatherWire.WindSeed) == true)
            {
                rows.Add(AdminEntry("Initial wind toward east 6 (LAB)", AdminWeatherWire.WindSeed,
                    () => PrepareAdminWeather(weather,AdminWeatherWire.WindSeed,1),WeatherCanPrepare(weather)));
                rows.Add(AdminEntry("Initial wind toward east 12 (LAB)", AdminWeatherWire.WindSeed,
                    () => PrepareAdminWeather(weather,AdminWeatherWire.WindSeed,2),WeatherCanPrepare(weather)));
            }
            var text = new StringBuilder("Your bubble #").Append(weather.Bubble).Append(" / epoch ").Append(weather.Epoch)
                .Append(" / leader #").Append(weather.Leader);
            double ageOffset = Math.Max(0, Time.unscaledTime - _adminWeatherAt);
            if (weather.EnvironmentAgeMs < 0) text.Append("\nWind / waves: no report.");
            else
            {
                double age = weather.EnvironmentAgeMs / 1000d + ageOffset;
                text.Append("\nWind ").Append(weather.Wind.x.ToString("0.0", CultureInfo.InvariantCulture)).Append(", ")
                    .Append(weather.Wind.y.ToString("0.0", CultureInfo.InvariantCulture)).Append(", ")
                    .Append(weather.Wind.z.ToString("0.0", CultureInfo.InvariantCulture)).Append(" (").Append(age.ToString("0", CultureInfo.InvariantCulture))
                    .Append(age>AdminWeatherWire.FreshMs/1000d ? "s old; stale)" : "s old)");
                if (weather.HasWaves) text.Append("\nNative wave magnitude ").Append(weather.WavesMagnitude.ToString("0.00", CultureInfo.InvariantCulture))
                    .Append(", inertia ").Append(weather.WavesInertia.ToString("0.00", CultureInfo.InvariantCulture)).Append(" (not metres)");
                if (weather.HasCrest) text.Append("\nCrest multiplier ").Append(weather.CrestMultiplier.ToString("0.00", CultureInfo.InvariantCulture));
            }
            if (weather.StormAgeMs < 0) text.Append("\nStorms: no report.");
            else text.Append("\nStorms active ").Append(weather.ActiveStorms).Append("/").Append(weather.StormCount)
                .Append(" (").Append((weather.StormAgeMs / 1000d + ageOffset).ToString("0", CultureInfo.InvariantCulture))
                .Append(weather.StormAgeMs/1000d+ageOffset>AdminWeatherWire.FreshMs/1000d?"s old; stale)":"s old; last report)");
            text.Append("\nInitial wind evolves naturally. Sustained wind, wave changes, rain/fog and single-step not qualified.");
            return text.ToString();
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
