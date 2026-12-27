using System;
using System.Collections.Generic;
using SailwindCoop.Net;

namespace SailwindCoop.Runtime
{
    // Private per-link typed request queue, independent of legacy text/F8 reply state.
    internal sealed partial class AdminWorkbenchClient
    {
        private const float GrantLifetime = 10f, DiscoveryInterval = 3f, RequestLifetime = 12f, ResultLifetime = 30f;
        private const int MaxPending = 32, MaxResults = 64;
        private readonly Func<bool> _ready;
        private readonly Func<long> _joinTicket;
        private readonly Func<float> _clock;
        private readonly Func<WorldAdminEnvelopeMsg,bool> _send;
        private readonly Dictionary<Guid, Pending> _pending = new Dictionary<Guid,Pending>();
        private readonly Dictionary<Guid, Result> _replies = new Dictionary<Guid,Result>();
        private AdminWorkbenchReply _grant;
        private float _grantUntil, _nextDiscovery;
        private long _ticket = long.MinValue;

        private sealed class Pending
        {
            public AdminWorkbenchPhase Phase;
            public Guid Op, Run, Preview;
            public string Action;
            public float Until, SentAt;
        }
        private sealed class Result
        {
            public AdminWorkbenchReply Reply;
            public float Until;
            public bool ReceivedFromServer;
        }

        internal AdminWorkbenchClient(Func<bool> ready, Func<long> joinTicket, Func<float> clock, Func<WorldAdminEnvelopeMsg,bool> send)
        {
            _ready=ready ?? throw new ArgumentNullException(nameof(ready));
            _joinTicket=joinTicket ?? throw new ArgumentNullException(nameof(joinTicket));
            _clock=clock ?? throw new ArgumentNullException(nameof(clock));
            _send=send ?? throw new ArgumentNullException(nameof(send));
        }
        internal AdminWorkbenchReply Grant
        {
            get
            {
                if (!Ready() || _clock() >= _grantUntil) return null;
                return _grant;
            }
        }
        internal bool CanOpen => Grant != null && Grant.Role != AdminWorkbenchRole.None;
        internal bool HasAction(string actionId) => Array.IndexOf(Grant?.Actions ?? Array.Empty<string>(), actionId) >= 0;

        private bool Ready()
        {
            if (_ticket != _joinTicket())
            {
                Reset();
                _ticket = _joinTicket();
            }
            if (!_ready())
            {
                Reset();
                return false;
            }
            return true;
        }

        internal void Reset()
        {
            _grant = null;
            _grantUntil = _nextDiscovery = 0;
            _pending.Clear();
            _replies.Clear();
        }

        internal bool Send(AdminWorkbenchRequest request)
        {
            if (request == null || !Ready()) return false;
            float now = _clock();
            Sweep(now);
            if (_pending.Count >= MaxPending || _pending.Count + _replies.Count >= MaxResults) return false;
            if (request.Phase != AdminWorkbenchPhase.Discover)
            {
                var grant = Grant;
                if (grant == null || !HasAction(request.ActionId)) return false;
                if (request.RunId == Guid.Empty) request.RunId = grant.RunId;
                if (request.RunId != grant.RunId && request.Phase != AdminWorkbenchPhase.Status) return false;
                if (request.Phase == AdminWorkbenchPhase.Prepare && request.OperationId == Guid.Empty)
                    request.OperationId = AdminWorkbenchWire.NewOperationId(request.RunId);
                if ((request.Phase == AdminWorkbenchPhase.Prepare || request.Phase == AdminWorkbenchPhase.Apply ||
                    request.Phase == AdminWorkbenchPhase.Status && request.RunId == grant.RunId) &&
                    !AdminWorkbenchWire.IsOperationForRun(request.OperationId, request.RunId)) return false;
            }
            if (request.RequestId == Guid.Empty) request.RequestId = Guid.NewGuid();
            if (_pending.ContainsKey(request.RequestId) || _replies.ContainsKey(request.RequestId)) return false;
            try
            {
                var packet = AdminWorkbenchWire.PackRequest(request);
                if (!_send(packet)) return false;
                _pending.Add(request.RequestId, new Pending {
                    Phase=request.Phase, Op=request.OperationId, Run=request.RunId, Preview=request.PreviewId,
                    Action=request.ActionId ?? "", SentAt=now, Until=now+RequestLifetime });
                return true;
            }
            catch (Exception) { return false; }
        }

        internal bool TryTake(Guid requestId, out AdminWorkbenchReply reply) =>
            TryTake(requestId,out reply,out _);

        // A synthetic Unknown on lost reply/grant invalidation is not an authoritative
        // server acknowledgement. Existing callers retain the original behavior.
        internal bool TryTake(Guid requestId,out AdminWorkbenchReply reply,out bool receivedFromServer)
        {
            reply=null;receivedFromServer=false;
            if(!Ready())return false;
            Sweep(_clock());
            if(!_replies.TryGetValue(requestId,out var result))return false;
            _replies.Remove(requestId);
            reply=result.Reply;receivedFromServer=result.ReceivedFromServer;return true;
        }

        internal void RefreshCapabilities()
        {
            if (!Ready()) return;
            float now = _clock();
            if (now < _nextDiscovery) return;
            _nextDiscovery = now + DiscoveryInterval;
            // Keep at most one discovery pending. Timeout expires its grant rather than
            // blindly keeping a cached admin hint after link or identity changes.
            Sweep(now);
            foreach (var p in _pending.Values) if (p.Phase == AdminWorkbenchPhase.Discover) return;
            Send(new AdminWorkbenchRequest { Phase=AdminWorkbenchPhase.Discover });
        }

        internal void Receive(WorldAdminEnvelopeMsg packet)
        {
            if (!Ready() || !AdminWorkbenchWire.TryReadReply(packet,out var reply) ||
                !_pending.TryGetValue(reply.RequestId,out var pending)) return;
            float now = _clock();
            if (now >= pending.Until || pending.Op != reply.OperationId || pending.Action != reply.ActionId ||
                (pending.Phase == AdminWorkbenchPhase.Apply && pending.Preview != reply.PreviewId &&
                    reply.Code != AdminWorkbenchCode.Denied && reply.Code != AdminWorkbenchCode.Conflict))
                return;
            // The authenticated server may rotate its workbench namespace. A
            // correlated explicit conflict/denial is not a new grant. Retire our
            // stale grant immediately and keep an outstanding Apply uncertain.
            // A successful mismatched Apply/Query remains a rejected packet.
            if (pending.Phase != AdminWorkbenchPhase.Discover)
            {
                if (reply.Role != AdminWorkbenchRole.None || reply.Actions.Length != 0 || reply.IsLab) return;
                bool changed = pending.Phase == AdminWorkbenchPhase.Status
                    ? _grant != null && reply.RunId != _grant.RunId
                    : pending.Run != reply.RunId;
                if (changed)
                {
                    if (pending.Phase != AdminWorkbenchPhase.Status &&
                        reply.Code != AdminWorkbenchCode.Conflict && reply.Code != AdminWorkbenchCode.Denied) return;
                    // If a status from an earlier epoch arrived after a newer
                    // discovery, ignore it, never replace current capabilities.
                    if (pending.Phase == AdminWorkbenchPhase.Status && reply.RunId == pending.Run &&
                        _grant != null && _grant.RunId != pending.Run) return;
                    _pending.Remove(reply.RequestId);
                    _grant = null; _grantUntil = _nextDiscovery = 0;
                    InvalidateGrantRequests(now);
                    _replies[reply.RequestId] = pending.Phase == AdminWorkbenchPhase.Apply
                        ? UncertainMutation(reply.RequestId, pending.Run, pending.Op, pending.Preview, pending.Action, now)
                        : new Result { Reply=reply, Until=now+ResultLifetime, ReceivedFromServer=true };
                    return;
                }
            }
            _pending.Remove(reply.RequestId);
            if (pending.Phase == AdminWorkbenchPhase.Discover)
            {
                if (reply.Code == AdminWorkbenchCode.Ok && reply.Role != AdminWorkbenchRole.None && now < pending.SentAt + GrantLifetime)
                {
                    // Invalidate queued observations and pending controls after a changed grant.
                    if (_grant != null && !SameGrant(_grant,reply)) InvalidateGrantRequests(now);
                    _grant = reply;
                    _grantUntil = pending.SentAt+GrantLifetime;
                }
                else
                {
                    _grant = null; _grantUntil = 0;
                    InvalidateGrantRequests(now);
                }
                return;
            }
            if (reply.Role != AdminWorkbenchRole.None || reply.Actions.Length != 0 || reply.IsLab) return;
            if (reply.Code == AdminWorkbenchCode.Denied)
            {
                _grant = null; _grantUntil=0;
                InvalidateGrantRequests(now);
            }
            _replies[reply.RequestId] = new Result { Reply=reply, Until=now+ResultLifetime, ReceivedFromServer=true };
        }

        // Capability refresh may race an outstanding apply. Drop stale reads and
        // previews, but do not erase the fact that a previously submitted
        // mutation has an unknown outcome within this still-current link.
        private void InvalidateGrantRequests(float now)
        {
            var uncertain = new Dictionary<Guid, Result>();
            foreach (var pair in _pending)
            {
                var p = pair.Value;
                if (p.Phase != AdminWorkbenchPhase.Apply && p.Phase != AdminWorkbenchPhase.Status) continue;
                uncertain[pair.Key] = UncertainMutation(pair.Key, p.Run, p.Op, p.Preview, p.Action, now);
            }
            foreach (var pair in _replies)
            {
                var r = pair.Value.Reply;
                if (r.OperationId == Guid.Empty || r.Code == AdminWorkbenchCode.Prepared) continue;
                uncertain[pair.Key] = UncertainMutation(pair.Key, r.RunId, r.OperationId, r.PreviewId, r.ActionId, now);
            }
            _pending.Clear();
            _replies.Clear();
            foreach(var pair in uncertain) _replies.Add(pair.Key, pair.Value);
        }

        private static Result UncertainMutation(Guid request, Guid run, Guid operation, Guid preview, string action, float now) =>
            new Result { Until=now+ResultLifetime, Reply=new AdminWorkbenchReply(AdminWorkbenchCode.Unknown,
                "Permission changed before the mutation outcome was consumed. Check the original operation status before sending another mutation.") {
                RequestId=request, RunId=run, OperationId=operation, PreviewId=preview, ActionId=action } };

        private static bool SameGrant(AdminWorkbenchReply a, AdminWorkbenchReply b)
        {
            if (a.RunId != b.RunId || a.Role != b.Role || a.IsLab != b.IsLab || a.Actions.Length != b.Actions.Length) return false;
            for(int i=0;i<a.Actions.Length;i++) if (a.Actions[i] != b.Actions[i]) return false;
            return true;
        }

        private void Sweep(float now)
        {
            var expired = new List<Guid>();
            foreach(var pair in _pending) if(now >= pair.Value.Until) expired.Add(pair.Key);
            foreach (Guid id in expired)
            {
                Pending pending = _pending[id];
                _pending.Remove(id);
                if (pending.Phase == AdminWorkbenchPhase.Discover) continue;
                // No authoritative apply receipt is not a failure/no-change proof.
                _replies[id] = new Result { Until=now+ResultLifetime, Reply=new AdminWorkbenchReply(AdminWorkbenchCode.Unknown,
                    pending.Phase == AdminWorkbenchPhase.Apply || pending.Phase == AdminWorkbenchPhase.Status
                        ? "No reply; check the operation status before attempting another mutation."
                        : "No authoritative reply; refresh the affected view.") {
                    RequestId=id, RunId=pending.Run, OperationId=pending.Op, PreviewId=pending.Preview, ActionId=pending.Action } };
            }
            expired.Clear();
            foreach(var pair in _replies) if(now >= pair.Value.Until) expired.Add(pair.Key);
            foreach (Guid id in expired) _replies.Remove(id);
        }
    }

}
