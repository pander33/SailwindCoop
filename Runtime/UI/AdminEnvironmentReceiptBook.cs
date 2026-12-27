using System;
using System.Collections.Generic;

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
            internal string Outcome { get; set; } = "Outcome not confirmed. Check this operation.";

            internal Receipt(Guid run, Guid operation, string action) { RunId = run; OperationId = operation; ActionId = action; }
            internal bool Matches(Guid run, Guid operation, string action) => run == RunId &&
                operation == OperationId && string.Equals(action, ActionId, StringComparison.Ordinal);
        }

        private readonly Dictionary<Scope, Receipt> _receipts = new Dictionary<Scope, Receipt>();
        internal Receipt Get(Scope scope) => scope.Valid && _receipts.TryGetValue(scope, out Receipt receipt) ? receipt : null;
        internal bool CanSubmit(Scope scope) => scope.Valid && _receipts.Count < MaxScopes && Get(scope) == null;

        // The caller records only after Send(Apply) accepted the request. A Prepare, a canceled
        // preview or a refused send is not a submitted effect and must not occupy a scope.
        internal bool RecordSent(Scope scope, Guid run, Guid operation, string action)
        {
            if (!CanSubmit(scope) || run == Guid.Empty || operation == Guid.Empty || string.IsNullOrEmpty(action)) return false;
            _receipts.Add(scope, new Receipt(run, operation, action));
            return true;
        }

        internal bool RecordOutcome(Scope scope, Guid run, Guid operation, string action, string outcome)
        {
            var receipt = Get(scope);
            if (receipt == null || !receipt.Matches(run, operation, action)) return false;
            if (!string.IsNullOrEmpty(outcome)) receipt.Outcome = outcome.Length > 1024 ? outcome.Substring(0, 1024) : outcome;
            return true;
        }

        internal bool Dismiss(Scope scope, Receipt expected, bool inspected)
        {
            // Deliberate acknowledgement only, never on Back, timeout, role change or preview reset.
            if (!inspected || expected == null || !ReferenceEquals(Get(scope), expected)) return false;
            return _receipts.Remove(scope);
        }
    }
}
