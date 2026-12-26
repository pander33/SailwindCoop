using System;
using System.Collections.Generic;

namespace SailwindCoop.Runtime
{
    // Snapshot the capability scope of this particular workbench visit. A refreshed grant
    // with the same authority is fine; a new link, run, role, mode or action set is not.
    internal sealed class AdminMenuScope
    {
        private readonly object _session;
        private readonly long _joinTicket;
        private readonly ulong _sessionId;
        private readonly Guid _runId;
        private readonly byte _role;
        private readonly bool _lab;
        private readonly HashSet<string> _actions;

        private AdminMenuScope(object session, long joinTicket, ulong sessionId, Guid runId,
            byte role, bool lab, string[] actions)
        {
            _session = session;
            _joinTicket = joinTicket;
            _sessionId = sessionId;
            _runId = runId;
            _role = role;
            _lab = lab;
            _actions = new HashSet<string>(actions, StringComparer.Ordinal);
        }

        internal static AdminMenuScope Capture(object session, long joinTicket, ulong sessionId,
            Guid runId, byte role, bool lab, string[] actions)
        {
            if (session == null || sessionId == 0 || runId == Guid.Empty || role == 0 ||
                actions == null || actions.Length == 0) return null;
            foreach (string action in actions)
                if (string.IsNullOrEmpty(action)) return null;
            return new AdminMenuScope(session, joinTicket, sessionId, runId, role, lab, actions);
        }

        internal bool Matches(object session, long joinTicket, ulong sessionId, Guid runId,
            byte role, bool lab, string[] actions) => ReferenceEquals(_session, session) &&
            _joinTicket == joinTicket && _sessionId == sessionId && _runId == runId &&
            _role == role && _lab == lab && actions != null && _actions.SetEquals(actions);
    }
}
