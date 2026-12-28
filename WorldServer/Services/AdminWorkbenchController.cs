using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    // Server-thread only. Operation IDs are scoped to a bounded workbench epoch;
    // a domain adapter owns durable, actor-bound idempotency across epoch rotation/restart.
    internal sealed class AdminWorkbenchController
    {
        internal const long PreviewLifetimeMs = 30_000, ReceiptLifetimeMs = 10*60_000;
        private const int MaxOperations = 2048, MaxActivePreviewsPerActor = 8, MaxActivePreviews = 64;
        private readonly AdminWorkbenchRegistry _registry;
        private Guid _run = Guid.NewGuid();
        internal bool IsCurrentWorkbenchRun(Guid run)=>run!=Guid.Empty&&run==_run;
        private readonly Dictionary<Guid, Operation> _operations = new Dictionary<Guid, Operation>();
        private readonly Action<string> _audit;
        // No timer or collection scan on an idle world once transient data is released.
        private long _nextExpiryAt = long.MaxValue;

        private sealed class Operation
        {
            public Guid Actor, Preview;
            public string Key;
            public WorldClientSession Session;
            public WeakReference<WorldClientSession> NativeSession;
            public uint SessionId, Subscription;
            public ScopedJoinKey Join;
            public AdminWorkbenchRequest Request;
            public byte[] Fingerprint;
            public AdminWorkbenchRole Role;
            public bool Lab;
            public ulong Acl;
            public long Expires, ReceiptExpires, NativeDeadline;
            public object State;
            public AdminWorkbenchReply PreviewReply, Terminal;
        }

        internal AdminWorkbenchController(AdminWorkbenchRegistry registry, Action<string> audit = null)
        {
            _registry = registry ?? throw new ArgumentNullException(nameof(registry));
            _audit = audit;
        }

        internal AdminWorkbenchReply Handle(WorldClientSession session, AdminWorkbenchRole role, bool lab, ulong acl,
            long now, AdminWorkbenchRequest r)
        {
            AdminWorkbenchReply Finish(AdminWorkbenchReply reply, Guid preview = default(Guid))
            {
                if (reply == null) reply = new AdminWorkbenchReply(AdminWorkbenchCode.Unknown, "No authoritative result.");
                // Domain adapters cannot fabricate a grant or choose the actor/operation/run.
                var stamped = new AdminWorkbenchReply(reply.Code, reply.Message, CloneBytes(reply.Payload)) {
                    RequestId = r.RequestId, OperationId = r.OperationId, RunId = _run, PreviewId = preview, ActionId = r.ActionId ?? "" };
                if (!Fits(stamped))
                    return new AdminWorkbenchReply(AdminWorkbenchCode.Unknown, "Response exceeded the workbench contract.") {
                        RequestId = r.RequestId, OperationId = r.OperationId, RunId = _run, ActionId = r.ActionId ?? "", PreviewId = preview };
                return stamped;
            }
            AdminWorkbenchReply Result(AdminWorkbenchCode code, string message) => Finish(new AdminWorkbenchReply(code,message));

            if (r == null) return new AdminWorkbenchReply(AdminWorkbenchCode.Invalid, "Invalid request.");
            if (!AdminWorkbenchWire.IsValidRequest(r)) return Result(AdminWorkbenchCode.Invalid, "Invalid request.");
            if (session == null || role == AdminWorkbenchRole.None || session.PlayerId == Guid.Empty || string.IsNullOrEmpty(session.IdentityPubKeyHex))
                return Result(AdminWorkbenchCode.Denied, "Admin privileges required.");

            // Handle can run between ordinary host ticks; never accept an expired preview.
            TickExpiry(now);

            if (r.Phase == AdminWorkbenchPhase.Discover)
            {
                RotateWhenQuiescent(now);
                var reply = Finish(new AdminWorkbenchReply(AdminWorkbenchCode.Ok));
                reply.Role = role; reply.IsLab = lab;
                reply.Actions = _registry.Entries.Values.Where(e => Allowed(e, role, lab))
                    .Select(e => e.ActionId).OrderBy(id => id, StringComparer.Ordinal).ToArray();
                return reply;
            }

            if (!_registry.Entries.TryGetValue(r.ActionId, out var entry))
                return Result(AdminWorkbenchCode.Unsupported, "Action is not supported.");
            if (!Allowed(entry, role, lab))
                return Result(AdminWorkbenchCode.Denied, "Action is not permitted in this role or world.");
            if (r.Phase != AdminWorkbenchPhase.Status && r.RunId != _run)
                return Result(AdminWorkbenchCode.Conflict, "Workbench epoch changed; refresh capabilities and check older operation status.");
            if ((r.Phase == AdminWorkbenchPhase.Prepare || r.Phase == AdminWorkbenchPhase.Apply ||
                r.Phase == AdminWorkbenchPhase.Status && r.RunId == _run) &&
                !AdminWorkbenchWire.IsOperationForRun(r.OperationId, _run))
                return Result(AdminWorkbenchCode.Conflict, "Operation ID does not belong to this workbench epoch.");

            if (r.Phase == AdminWorkbenchPhase.Query)
            {
                if (entry.Query == null) return Result(AdminWorkbenchCode.Invalid, "Action requires prepare and apply.");
                try { return Finish(entry.Query(session, CloneRequest(r))); }
                catch (Exception) { return Result(AdminWorkbenchCode.Failed, "Read failed."); }
            }
            if (entry.Prepare == null) return Result(AdminWorkbenchCode.Invalid, "Action is read only.");

            _operations.TryGetValue(r.OperationId, out var previous);
            // Old run status deliberately goes straight to the durable adapter:
            // a new run may have admitted an unrelated operation with that ID.
            if (r.Phase == AdminWorkbenchPhase.Status && r.RunId != _run)
                return DurableStatus(entry, session, r, Finish, Result);
            if (previous != null && (!SameActor(previous, session) || previous.Request.ActionId != r.ActionId))
                return Result(AdminWorkbenchCode.Conflict, "Operation belongs to a different actor or action.");

            if (r.Phase == AdminWorkbenchPhase.Status)
            {
                if (previous?.Terminal != null && (entry.WaitForNativeAck ||
                    previous.Terminal.Code != AdminWorkbenchCode.Pending && previous.Terminal.Code != AdminWorkbenchCode.Unknown))
                    return Finish(previous.Terminal, previous.Preview);
                if (previous != null && previous.Terminal == null)
                {
                    if (!SamePreview(previous, session, role, lab, acl)) return Result(AdminWorkbenchCode.Conflict, "Preview no longer belongs to this grant.");
                    return Finish(previous.PreviewReply, previous.Preview);
                }
                return DurableStatus(entry, session, r, Finish, Result);
            }

            if (r.Phase == AdminWorkbenchPhase.Prepare)
            {
                if (previous != null)
                {
                    if (!previous.Fingerprint.SequenceEqual(Fingerprint(r.Payload)))
                        return Result(AdminWorkbenchCode.Conflict, "Operation ID already has a different intent.");
                    if (previous.Terminal != null) return Finish(previous.Terminal, previous.Preview);
                    if (!SamePreview(previous, session, role, lab, acl))
                        return Result(AdminWorkbenchCode.Conflict, "Preview no longer belongs to this grant.");
                    return Finish(previous.PreviewReply, previous.Preview);
                }
                if (_operations.Count >= MaxOperations)
                {
                    // A saturated epoch cannot accept another intent. If no preview
                    // remains live, retire its namespace atomically and require fresh
                    // discovery/new operation ID, rather than silently recycling IDs.
                    if (RotateWhenQuiescent(now))
                        return Result(AdminWorkbenchCode.Conflict, "Workbench epoch changed; refresh capabilities before preparing a new operation.");
                    return Result(AdminWorkbenchCode.Expired, "Waiting for existing previews to complete or expire. Refresh shortly.");
                }
                if (_operations.Values.Count(o => o.Terminal == null) >= MaxActivePreviews ||
                    _operations.Values.Count(o => o.Terminal == null && SameActor(o, session)) >= MaxActivePreviewsPerActor)
                    return Result(AdminWorkbenchCode.Expired, "Too many open previews; wait for completion or expiry.");
                try
                {
                    var frozen = CloneRequest(r);
                    var prepared = entry.Prepare(session, CloneRequest(frozen));
                    if (prepared?.Reply == null) return Result(AdminWorkbenchCode.Failed, "No preview was produced.");
                    var previewId = Guid.NewGuid();
                    var preview = Finish(prepared.Reply, previewId);
                    if (preview.Code != AdminWorkbenchCode.Prepared) { preview.PreviewId = Guid.Empty; return preview; }
                    var op = new Operation { Actor=session.PlayerId, Key=session.IdentityPubKeyHex, Session=session,
                        Request=frozen, SessionId=session.SessionId, Subscription=session.SubscriptionId, Join=session.ScopedJoin,
                        Fingerprint=Fingerprint(frozen.Payload), Preview=previewId, Role=role, Lab=lab, Acl=acl, Expires=now+PreviewLifetimeMs,
                        State=prepared.State, PreviewReply=CloneReply(prepared.Reply) };
                    _operations.Add(r.OperationId,op);
                    _nextExpiryAt = Math.Min(_nextExpiryAt, op.Expires);
                    return preview;
                }
                catch (Exception) { return Result(AdminWorkbenchCode.Failed, "Preview failed."); }
            }

            if (previous == null || r.PreviewId != previous.Preview)
                return Result(AdminWorkbenchCode.Conflict, "Preview is unknown or does not match.");
            if (previous.Terminal != null) return Finish(previous.Terminal, previous.Preview);
            if (!SamePreview(previous, session, role, lab, acl))
                return Result(AdminWorkbenchCode.Conflict, "Preview no longer belongs to this grant.");
            // Mark consumed before invoking a domain mutation. If publication fails
            // after the WAL commit, a retry cannot re-enter the handler.
            var state = previous.State;
            previous.State = null;
            previous.Session = null;
            previous.PreviewReply = null;
            previous.ReceiptExpires = now + ReceiptLifetimeMs;
            _nextExpiryAt = Math.Min(_nextExpiryAt, previous.ReceiptExpires);
            previous.Terminal = new AdminWorkbenchReply(AdminWorkbenchCode.Unknown, "Authoritative outcome unknown; request status.");
            AdminWorkbenchReply outcome;
            try
            {
                outcome = Finish(entry.Apply(session, CloneRequest(previous.Request), state), previous.Preview);
                if (outcome.Code == AdminWorkbenchCode.Prepared || outcome.Code == AdminWorkbenchCode.Ok)
                    outcome.Code = AdminWorkbenchCode.Unknown;
            }
            catch (Exception)
            {
                outcome = Finish(previous.Terminal, previous.Preview);
            }
            previous.Terminal = CloneReply(outcome);
            if (entry.WaitForNativeAck && outcome.Code == AdminWorkbenchCode.Pending)
            {
                // Verify exact connection identity without keeping a detached
                // session or its object graph alive while waiting for the ACK.
                previous.NativeSession = new WeakReference<WorldClientSession>(session);
                previous.NativeDeadline = now + entry.NativeAckLifetimeMs;
                _nextExpiryAt = Math.Min(_nextExpiryAt, previous.NativeDeadline);
            }
            previous.Request.Payload = Array.Empty<byte>();
            // V2 retains technical dedup/status receipts, not an operator-visible
            // action history or standard-log copy. Leave the existing V1 audit intact.
            if (!entry.ReceiptOnly)
            {
                try { _audit?.Invoke("Workbench " + r.ActionId + " actor=" + session.PlayerId.ToString("N") +
                    " operation=" + r.OperationId.ToString("N") + " result=" + outcome.Code); } catch { }
            }
            return outcome;
        }

        // A domain's authenticated native ACK may finalize an existing temporary
        // receipt; it cannot re-enter Apply or create an operation. The caller
        // must independently revalidate the native sender, actor grant and route.
        internal bool TryResolvePending(Guid run, Guid operation, WorldClientSession actor,
            string actionId, long now, AdminWorkbenchRole role, bool lab, ulong acl, AdminWorkbenchReply result)
        {
            if (!IsCurrentWorkbenchRun(run) || actor == null || result == null ||
                !_operations.TryGetValue(operation, out var op) || op.NativeDeadline == 0 ||
                now >= op.NativeDeadline || now >= op.ReceiptExpires ||
                op.Terminal?.Code != AdminWorkbenchCode.Pending || op.Request.ActionId != actionId ||
                !SameActor(op, actor) || op.NativeSession == null ||
                !op.NativeSession.TryGetTarget(out var original) || !ReferenceEquals(original, actor) ||
                op.SessionId != actor.SessionId || op.Subscription != actor.SubscriptionId || !op.Join.Equals(actor.ScopedJoin))
                return false;
            // Exact previously frozen grant, not merely a currently authorized
            // role. A revocation followed by regrant must never revive an ACK.
            if (op.Role != role || op.Lab != lab || op.Acl != acl)
            {
                ExpireNativeAcknowledgement(op);
                return false;
            }
            switch (result.Code)
            {
                case AdminWorkbenchCode.Applied:
                case AdminWorkbenchCode.Partial:
                case AdminWorkbenchCode.Failed:
                case AdminWorkbenchCode.Conflict:
                case AdminWorkbenchCode.Denied:
                case AdminWorkbenchCode.Unknown:
                    break;
                default: return false;
            }
            var terminal = CloneReply(result);
            terminal.RequestId = op.Request.RequestId;
            terminal.RunId = _run;
            terminal.OperationId = operation;
            terminal.PreviewId = op.Preview;
            terminal.ActionId = actionId;
            if (!Fits(terminal)) return false;
            op.Terminal = terminal;
            op.NativeSession = null;
            op.NativeDeadline = 0;
            return true;
        }

        private static AdminWorkbenchReply DurableStatus(AdminWorkbenchRegistry.Entry entry, WorldClientSession session,
            AdminWorkbenchRequest request, Func<AdminWorkbenchReply, Guid, AdminWorkbenchReply> finish,
            Func<AdminWorkbenchCode,string,AdminWorkbenchReply> result)
        {
            if (entry.Status == null) return result(AdminWorkbenchCode.Unknown, "No retained receipt; inspect the world, do not repeat blindly.");
            try { return finish(entry.Status(session, CloneRequest(request)), Guid.Empty); }
            catch (Exception) { return result(AdminWorkbenchCode.Unknown, "Could not resolve durable status."); }
        }

        // Keep the entire bounded ID fence until no valid preview remains. The
        // new namespace increments its eight-byte epoch, so no operation from
        // an earlier in-process epoch can be reintroduced by changing RunId.
        // Old Status is handled only by durable actor-bound adapters.
        private bool RotateWhenQuiescent(long now)
        {
            if (_operations.Count < MaxOperations) return false;
            TickExpiry(now);
            if (_operations.Values.Any(o => o.Terminal == null || o.NativeDeadline != 0)) return false;
            byte[] next = _run.ToByteArray();
            for (int i = 0; i < 8; i++) { next[i] = unchecked((byte)(next[i] + 1)); if (next[i] != 0) break; }
            _run = new Guid(next);
            _operations.Clear();
            _nextExpiryAt = long.MaxValue;
            return true;
        }

        private static void ExpireNativeAcknowledgement(Operation op)
        {
            op.NativeDeadline = 0;
            op.NativeSession = null;
            op.Terminal = new AdminWorkbenchReply(AdminWorkbenchCode.Unknown,
                "Native application was not confirmed. Inspect the world; do not retry blindly.");
        }

        // Real server time, including a paused world or a last preview abandoned
        // by a disconnected peer. Keep only the existing dedup fence after expiry.
        internal void TickExpiry(long now)
        {
            if (now < _nextExpiryAt) return;
            long next = long.MaxValue;
            foreach (var op in _operations.Values)
            {
                if (op.Terminal == null)
                {
                    if (now >= op.Expires) Expire(op);
                    else next = Math.Min(next,op.Expires);
                }
                if (op.NativeDeadline != 0)
                {
                    if (now >= op.NativeDeadline) ExpireNativeAcknowledgement(op);
                    else next = Math.Min(next,op.NativeDeadline);
                }
                if (op.ReceiptExpires == 0) continue;
                if (now < op.ReceiptExpires) next = Math.Min(next,op.ReceiptExpires);
                else
                {
                    op.Terminal = new AdminWorkbenchReply(AdminWorkbenchCode.Unknown, "Receipt expired. Inspect the world or check durable status.");
                    op.ReceiptExpires = 0;
                    op.Request.Payload = Array.Empty<byte>();
                }
            }
            _nextExpiryAt = next;
        }

        private static bool Allowed(AdminWorkbenchRegistry.Entry e, AdminWorkbenchRole role, bool lab) =>
            role >= e.MinRole && (!e.LabOnly || lab);
        private static bool SameActor(Operation op, WorldClientSession session) =>
            op.Actor == session.PlayerId && string.Equals(op.Key, session.IdentityPubKeyHex, StringComparison.Ordinal);
        private static bool SamePreview(Operation op, WorldClientSession session, AdminWorkbenchRole role, bool lab, ulong acl) =>
            ReferenceEquals(op.Session, session) && op.Subscription == session.SubscriptionId && op.Join.Equals(session.ScopedJoin) &&
            op.Role == role && op.Lab == lab && op.Acl == acl;
        private static void Expire(Operation op)
        {
            op.State = null;
            op.Session = null;
            op.PreviewReply = null;
            op.Request.Payload = Array.Empty<byte>();
            op.Terminal = new AdminWorkbenchReply(AdminWorkbenchCode.Expired, "Preview expired; obtain a new one.");
        }
        private static bool Fits(AdminWorkbenchReply r)
        {
            try { AdminWorkbenchWire.PackReply(r); return true; }
            catch (Exception) { return false; }
        }
        private static byte[] Fingerprint(byte[] payload)
        {
            using var sha = SHA256.Create();
            return sha.ComputeHash(payload);
        }
        private static byte[] CloneBytes(byte[] b) => b == null || b.Length == 0 ? Array.Empty<byte>() : (byte[])b.Clone();
        private static AdminWorkbenchRequest CloneRequest(AdminWorkbenchRequest r) => new AdminWorkbenchRequest {
            RequestId=r.RequestId, OperationId=r.OperationId, RunId=r.RunId, PreviewId=r.PreviewId,
            Phase=r.Phase, ActionId=r.ActionId, Payload=CloneBytes(r.Payload) };
        private static AdminWorkbenchReply CloneReply(AdminWorkbenchReply r) => new AdminWorkbenchReply(r.Code,r.Message,CloneBytes(r.Payload));
    }
}
