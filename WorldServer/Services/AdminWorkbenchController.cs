using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    // Server-thread only. Operation IDs are never silently reused within a run;
    // a domain adapter owns durable, actor-bound idempotency across process restarts.
    internal sealed class AdminWorkbenchController
    {
        internal const long PreviewLifetimeMs = 30_000, ReceiptLifetimeMs = 10*60_000;
        private const int MaxOperations = 2048, MaxActivePreviewsPerActor = 8, MaxActivePreviews = 64;
        private readonly AdminWorkbenchRegistry _registry;
        private readonly Guid _run = Guid.NewGuid();
        private readonly Dictionary<Guid, Operation> _operations = new Dictionary<Guid, Operation>();
        private readonly Action<string> _audit;

        private sealed class Operation
        {
            public Guid Actor, Preview;
            public string Key;
            public WorldClientSession Session;
            public uint Subscription;
            public ScopedJoinKey Join;
            public AdminWorkbenchRequest Request;
            public byte[] Fingerprint;
            public AdminWorkbenchRole Role;
            public bool Lab;
            public ulong Acl;
            public long Expires, ReceiptExpires;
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

            if (r.Phase == AdminWorkbenchPhase.Discover)
            {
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
                return Result(AdminWorkbenchCode.Conflict, "World run changed; refresh capabilities.");

            if (r.Phase == AdminWorkbenchPhase.Query)
            {
                if (entry.Query == null) return Result(AdminWorkbenchCode.Invalid, "Action requires prepare and apply.");
                try { return Finish(entry.Query(session, CloneRequest(r))); }
                catch (Exception) { return Result(AdminWorkbenchCode.Failed, "Read failed."); }
            }
            if (entry.Prepare == null) return Result(AdminWorkbenchCode.Invalid, "Action is read only.");

            // Expiration clears heavy snapshots and payloads, never the ID fence.
            // No old operation can become a new operation after expiry.
            foreach (var op in _operations.Values)
            {
                if (op.Terminal == null && now >= op.Expires) Expire(op);
                if (op.Terminal != null && op.ReceiptExpires != 0 && now >= op.ReceiptExpires)
                {
                    op.Terminal = new AdminWorkbenchReply(AdminWorkbenchCode.Unknown, "Receipt expired. Inspect the world or check durable status.");
                    op.ReceiptExpires = 0;
                    op.Request.Payload = Array.Empty<byte>();
                }
            }

            _operations.TryGetValue(r.OperationId, out var previous);
            // Old run status deliberately goes straight to the durable adapter:
            // a new run may have admitted an unrelated operation with that ID.
            if (r.Phase == AdminWorkbenchPhase.Status && r.RunId != _run)
                return DurableStatus(entry, session, r, Finish, Result);
            if (previous != null && (!SameActor(previous, session) || previous.Request.ActionId != r.ActionId))
                return Result(AdminWorkbenchCode.Conflict, "Operation belongs to a different actor or action.");

            if (r.Phase == AdminWorkbenchPhase.Status)
            {
                if (previous?.Terminal != null && previous.Terminal.Code != AdminWorkbenchCode.Pending &&
                    previous.Terminal.Code != AdminWorkbenchCode.Unknown)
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
                if (_operations.Count >= MaxOperations || _operations.Values.Count(o => o.Terminal == null) >= MaxActivePreviews ||
                    _operations.Values.Count(o => o.Terminal == null && SameActor(o, session)) >= MaxActivePreviewsPerActor)
                    return Result(AdminWorkbenchCode.Expired, "Workbench operation budget exhausted or too many open previews.");
                try
                {
                    var frozen = CloneRequest(r);
                    var prepared = entry.Prepare(session, CloneRequest(frozen));
                    if (prepared?.Reply == null) return Result(AdminWorkbenchCode.Failed, "No preview was produced.");
                    var previewId = Guid.NewGuid();
                    var preview = Finish(prepared.Reply, previewId);
                    if (preview.Code != AdminWorkbenchCode.Prepared) { preview.PreviewId = Guid.Empty; return preview; }
                    var op = new Operation { Actor=session.PlayerId, Key=session.IdentityPubKeyHex, Session=session,
                        Request=frozen, Subscription=session.SubscriptionId, Join=session.ScopedJoin,
                        Fingerprint=Fingerprint(frozen.Payload), Preview=previewId, Role=role, Lab=lab, Acl=acl, Expires=now+PreviewLifetimeMs,
                        State=prepared.State, PreviewReply=CloneReply(prepared.Reply) };
                    _operations.Add(r.OperationId,op);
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
            previous.Request.Payload = Array.Empty<byte>();
            // Deliberately omit payloads, names, arbitrary handler text and transport addresses.
            try { _audit?.Invoke("Workbench " + r.ActionId + " actor=" + session.PlayerId.ToString("N") +
                " operation=" + r.OperationId.ToString("N") + " result=" + outcome.Code); } catch { }
            return outcome;
        }

        private static AdminWorkbenchReply DurableStatus(AdminWorkbenchRegistry.Entry entry, WorldClientSession session,
            AdminWorkbenchRequest request, Func<AdminWorkbenchReply, Guid, AdminWorkbenchReply> finish,
            Func<AdminWorkbenchCode,string,AdminWorkbenchReply> result)
        {
            if (entry.Status == null) return result(AdminWorkbenchCode.Unknown, "No retained receipt; inspect the world, do not repeat blindly.");
            try { return finish(entry.Status(session, CloneRequest(request)), Guid.Empty); }
            catch (Exception) { return result(AdminWorkbenchCode.Unknown, "Could not resolve durable status."); }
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
