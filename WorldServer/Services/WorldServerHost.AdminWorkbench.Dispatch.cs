using System;
using System.Collections.Generic;
using System.Text;
using LiteNetLib;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        private AdminWorkbenchController _adminWorkbench;
        private string _workbenchWorld;
        private ulong _workbenchEpoch;
        private readonly Queue<string> _workbenchAudit = new Queue<string>();
        private long _workbenchWindowAt;
        private int _workbenchWindowCount;
        partial void CheckAdminWorkbenchLab(ref bool isolated);

        private bool WorkbenchLabActive()
        {
            bool isolated = false;
            try { CheckAdminWorkbenchLab(ref isolated); }
            catch (Exception) { return false; } // unavailable proof must never grant LAB privileges
            return isolated;
        }

        private AdminWorkbenchController AdminWorkbenchController()
        {
            if (_adminWorkbench != null && _workbenchWorld == Database.WorldId && _workbenchEpoch == Database.WorldEpoch)
                return _adminWorkbench;
            _workbenchAudit.Clear();
            _workbenchWorld = Database.WorldId;
            _workbenchEpoch = Database.WorldEpoch;
            var registry = new AdminWorkbenchRegistry();
            registry.AddRead("workbench.audit", (_, request) =>
            {
                if (request.Payload.Length != 0) return new AdminWorkbenchReply(AdminWorkbenchCode.Invalid, "Unexpected audit payload.");
                var result = new StringBuilder();
                foreach (string row in _workbenchAudit)
                {
                    if (result.Length + row.Length + 1 > AdminWorkbenchWire.MaxMessageBytes) break;
                    if (result.Length != 0) result.Append('\n');
                    result.Append(row);
                }
                return new AdminWorkbenchReply(AdminWorkbenchCode.Ok,
                    result.Length == 0 ? "No workbench mutations recorded this run." : result.ToString());
            }, AdminWorkbenchRole.Operator);
            RegisterAdminObserve(registry);
            RegisterAdminCatalog(registry);
            RegisterAdminPlayersVessels(registry);
            RegisterAdminPlayerGifts(registry);
            RegisterAdminEnvironment(registry);
            RegisterAdminQuarantine(registry);
            RegisterAdminBodyFlight(registry);
            RegisterAdminInspector(registry);
            RegisterAdminObjectEdit(registry);
            RegisterAdminPlayerSupport(registry);
            RegisterAdminV2Environment(registry);
            RegisterAdminLabPresets(registry);
            _adminWorkbench = new AdminWorkbenchController(registry, RecordWorkbenchAudit);
            return _adminWorkbench;
        }

        private void RecordWorkbenchAudit(string row)
        {
            // Fixed grammar only. Never log opaque user action payloads or authentication secrets.
            string entry = DateTime.UtcNow.ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture) + " " + row;
            if (_workbenchAudit.Count >= 6) _workbenchAudit.Dequeue();
            _workbenchAudit.Enqueue(entry);
            EmitLog(entry);
        }

        private AdminWorkbenchRole ResolveWorkbenchRole(WorldClientSession session)
        {
            if (session == null || session.Stage != PeerJoinStage.Playing || !session.Routing.IsPlaying ||
                !_sessionsById.TryGetValue(session.SessionId, out var bound) || !ReferenceEquals(session, bound) ||
                !_onlineSessionByPlayerId.TryGetValue(session.PlayerId, out uint boundId) || boundId != session.SessionId ||
                session.PlayerId == Guid.Empty || session.IdentityPubKeyHex?.Length != 64 ||
                RequiresScopedAuthorityV1 && (!session.ScopedGrantSent || session.ScopedResnapshotSent || !VerifyScopedJoinScope(session)) ||
                Identity.IsBanned(session.PlayerId, session.IdentityPubKeyHex))
                return AdminWorkbenchRole.None;

            // Prefer the canonical local-route proof. Older Embedded shells grant
            // the verified owner's identity explicitly. Neither loopback address,
            // Steam friendship, inproc string nor possession of a legacy token grants rights.
            if (IsVerifiedEmbeddedOwnerBypassingSessionLock(session, session.PlayerId, session.IdentityPubKeyHex))
                return AdminWorkbenchRole.Owner;
            var role = Identity.WorkbenchRole(session.PlayerId, session.IdentityPubKeyHex);
            if (EmbeddedOwnerPlayerId != Guid.Empty && session.PlayerId == EmbeddedOwnerPlayerId && role == AdminWorkbenchRole.Operator)
                return AdminWorkbenchRole.Owner;
            return role;
        }

        internal void HandleAdminWorkbenchRequest(WorldClientSession session, WorldAdminEnvelopeMsg packet)
        {
            if (_disposed || IsDraining || PreparingStop || _offlineMaintenanceMode ||
                session == null || !session.SupportsAdminWorkbenchV1 || session.Stage != PeerJoinStage.Playing ||
                packet.SubType != AdminWorkbenchWire.RequestSubtype) return;

            long now = ClockMs; // real server monotonic time, not the adjustable game clock
            if (now - session.AdminWorkbenchBudgetAtMs >= 1000)
            {
                session.AdminWorkbenchBudgetAtMs = now;
                session.AdminWorkbenchBudgetCount = 0;
            }
            if (session.AdminWorkbenchBudgetCount >= 12) return;
            session.AdminWorkbenchBudgetCount++;
            if (!AdminWorkbenchWire.TryReadRequest(packet, out var request)) return;
            if (ConsumeSupportHello(session,request)) return;
            if (ConsumePlayerMoveHello(session,request)) return;
            if (ConsumeBodyControl(session,request)) return;
            if (ConsumeGiveVesselWitness(session,request)) return;
            if (ConsumeEnvironmentControl(session, request)) return;
            if((session.AdminBodyFlight!=null||session.AdminDirectTeleportPending||session.AdminPlayerMoveToken!=Guid.Empty||session.AdminPlayerMoveLanding) && request.Phase!=AdminWorkbenchPhase.Discover && request.Phase!=AdminWorkbenchPhase.Status) return;
            var role = ResolveWorkbenchRole(session);
            if (role != AdminWorkbenchRole.None)
            {
                if (now - _workbenchWindowAt >= 1000) { _workbenchWindowAt = now; _workbenchWindowCount = 0; }
                if (_workbenchWindowCount >= 64) return;
                _workbenchWindowCount++;
            }

            // Mutation and publication happen on the existing server-thread path.
            // There is no secondary world authority or legacy raw command dispatch.
            bool lab = WorkbenchLabActive();
            if (AdminLabFence.IsLab(Database) && !lab) return; // A LAB must never fall back to LIVE.
            var result = AdminWorkbenchController().Handle(session, role, lab,
                Identity.WorkbenchAclRevision, now, request);
            if (_sessionsById.TryGetValue(session.SessionId,out var current) && ReferenceEquals(current,session))
                _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered,
                    AdminWorkbenchWire.PackReply(result));
        }
    }
}
