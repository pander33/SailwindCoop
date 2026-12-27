using System;
using System.Collections.Generic;
using SailwindCoop.Net;

namespace SailwindCoop.Runtime
{
    // One submitted environment operation per authenticated world/actor. The receipt belongs
    // to the visit's world identity, not to the transient link, preview or server run. Never
    // evict unresolved operations: stop admitting more scopes until the operator inspects them.
    internal sealed class AdminEnvironmentReceiptBook
    {
        internal const int MaxScopes = 32;

        internal readonly struct Scope : IEquatable<Scope>
        {
            // This is the canonical authenticated server/world/epoch/actor key
            // from DedicatedClientSession, never a display name or endpoint.
            internal readonly string Key;
            internal Scope(string authenticatedKey) { Key = authenticatedKey; }
            internal bool Valid => !string.IsNullOrEmpty(Key);
            public bool Equals(Scope other) => string.Equals(Key, other.Key, StringComparison.Ordinal);
            public override bool Equals(object obj) => obj is Scope other && Equals(other);
            public override int GetHashCode() => Key == null ? 0 : StringComparer.Ordinal.GetHashCode(Key);
        }

        internal sealed class Receipt
        {
            internal readonly Guid RunId, OperationId;
            internal readonly string ActionId;
            internal readonly AdminWeatherScope WeatherScope;
            internal readonly Guid PreviewId;
            internal bool DefinitiveWeatherOutcome { get; set; }
            internal string Outcome { get; set; } = "Outcome not confirmed. Check this operation.";

            internal Receipt(Guid run, Guid operation, string action,AdminWeatherScope weatherScope,Guid previewId)
            { RunId=run; OperationId=operation; ActionId=action; WeatherScope=weatherScope; PreviewId=previewId; }
            internal bool Matches(Guid run, Guid operation, string action) => run == RunId &&
                operation == OperationId && string.Equals(action, ActionId, StringComparison.Ordinal);
        }

        private readonly Dictionary<Scope, Receipt> _receipts = new Dictionary<Scope, Receipt>();
        internal Receipt Get(Scope scope) => scope.Valid && _receipts.TryGetValue(scope, out Receipt receipt) ? receipt : null;
        internal bool CanSubmit(Scope scope) => scope.Valid && _receipts.Count < MaxScopes && Get(scope) == null;

        // The caller records only after Send(Apply) accepted the request. A Prepare, a canceled
        // preview or a refused send is not a submitted effect and must not occupy a scope.
        internal bool RecordSent(Scope scope, Guid run, Guid operation, string action,
            AdminWeatherScope weatherScope=default,Guid previewId=default)
        {
            if (!CanSubmit(scope) || run == Guid.Empty || operation == Guid.Empty || string.IsNullOrEmpty(action)) return false;
            if(AdminWeatherScope.IsNativeAction(action) && (!weatherScope.Valid || previewId==Guid.Empty))return false;
            _receipts.Add(scope, new Receipt(run,operation,action,weatherScope,previewId));
            return true;
        }

        internal bool RecordOutcome(Scope scope, Guid run, Guid operation, string action, string outcome,
            AdminWorkbenchReply confirmed=null)
        {
            var receipt = Get(scope);
            if (receipt == null || !receipt.Matches(run, operation, action)) return false;
            if (!string.IsNullOrEmpty(outcome) && !receipt.DefinitiveWeatherOutcome)
                receipt.Outcome = outcome.Length > 1024 ? outcome.Substring(0, 1024) : outcome;
            // A pre-dispatch denial/conflict or missing old-run lookup is not
            // proof about the submitted operation. Require its exact preview.
            if(AdminWeatherScope.IsNativeAction(action) && confirmed!=null &&
                confirmed.RunId==run && confirmed.OperationId==operation && confirmed.ActionId==action &&
                confirmed.PreviewId==receipt.PreviewId &&
                (confirmed.Code==AdminWorkbenchCode.Applied || confirmed.Code==AdminWorkbenchCode.Failed ||
                 confirmed.Code==AdminWorkbenchCode.Conflict || confirmed.Code==AdminWorkbenchCode.Denied ||
                 confirmed.Code==AdminWorkbenchCode.Invalid || confirmed.Code==AdminWorkbenchCode.Expired))
                receipt.DefinitiveWeatherOutcome=true;
            return true;
        }

        internal bool CanDismiss(Scope scope,Receipt expected)
        {
            // Weather telemetry is independent of Apply and cannot prove an operation,
            // even if the scope, frame time or visible result appear to match. For V2
            // only the correlated technical receipt admits dismissal. A disposable
            // fresh LAB has a different scope and does not inherit this fence.
            return expected!=null && ReferenceEquals(Get(scope),expected) &&
                (!AdminWeatherScope.IsNativeAction(expected.ActionId) || expected.DefinitiveWeatherOutcome);
        }

        internal bool Dismiss(Scope scope, Receipt expected, bool inspected)
        {
            // Deliberate acknowledgement only, never on Back, timeout, role change or preview reset.
            if (!inspected || !CanDismiss(scope,expected)) return false;
            return _receipts.Remove(scope);
        }
    }
}
