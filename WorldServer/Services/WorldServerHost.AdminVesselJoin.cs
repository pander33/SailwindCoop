using System;
using System.IO;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    internal sealed class AdminVesselJoin
    {
        internal Guid Run, Operation, Vessel;
        internal ushort Boat;
        internal uint Generation, Subscription;
        internal ulong Acl;
        internal ScopedJoinKey Join;
        internal string Source;
    }

    public sealed partial class WorldServerHost
    {
        private void RegisterAdminVesselJoin(AdminWorkbenchRegistry registry)
        {
            registry.AddWrite(AdminRosterWire.TeleportToVessel, false, PrepareAdminVesselJoin, ApplyAdminVesselJoin,
                waitForNativeAck: true, receiptOnly: true, nativeAckLifetimeMs: 30000);
        }

        private bool AdminJoinDestination(WorldClientSession s, VesselRecord v) =>
            v != null && !v.IsStored && v.BoatIndex != 0 && v.BoatIndex != ushort.MaxValue &&
            v.Generation != 0 && v.ActiveYardVisitId == Guid.Empty && v.AllowsControls(s.PlayerId) &&
            IsReasonablePos(v.RealPos) && AdminDeckTeleportWire.Rotation(v.Rot);

        private bool AdminJoinSource(WorldClientSession s) =>
            !s.AdminDirectTeleportPending && s.AdminPlayerMoveToken == Guid.Empty && !s.AdminPlayerMoveLanding &&
            !s.AwaitingAdminDirectLanding && DeckRemoteWorkClear(s) &&
            Database.Players.TryGetValue(s.PlayerId, out var player) && player.HasCompletedInitialSpawn && !player.IsSleeping;

        private AdminWorkbenchPrepared PrepareAdminVesselJoin(WorldClientSession s, AdminWorkbenchRequest request)
        {
            AdminRosterTarget target;
            try { target = AdminRosterWire.ReadTarget(request.Payload); }
            catch (InvalidDataException) { return SupportBlock("Invalid vessel selection."); }
            if (!AdminJoinSource(s)) return SupportBlock("Stop flight and finish any movement or trade before boarding.");
            if (!Database.Vessels.TryGetValue(target.Id, out var v) || target.Generation != v.Generation ||
                !AdminJoinDestination(s, v)) return SupportBlock("Vessel changed, stored, private or in the shipyard.");
            if (s.AboardBoatIndex == v.BoatIndex) return SupportBlock("You are already aboard this vessel.");
            var plan = new AdminVesselJoin
            {
                Run = request.RunId, Operation = request.OperationId, Vessel = v.VesselId, Boat = v.BoatIndex,
                Generation = v.Generation, Subscription = s.SubscriptionId, Join = s.ScopedJoin,
                Acl = Identity.WorkbenchAclRevision, Source = SupportFence(s)
            };
            string label = string.IsNullOrWhiteSpace(v.CustomName) ? VesselCatalog.DescribeHull(v.PrefabIndex) : v.CustomName;
            string impact = "Teleport yourself to " + SupportText(label, 48) + " #" + v.BoatIndex +
                "?\nOnly you will move. Vessel ownership and crew stay unchanged.";
            return new AdminWorkbenchPrepared(new AdminWorkbenchReply(AdminWorkbenchCode.Prepared, impact,
                AdminRosterWire.WritePreview(new AdminRosterPreview { Impact = impact })), plan);
        }

        private AdminWorkbenchReply ApplyAdminVesselJoin(WorldClientSession s, AdminWorkbenchRequest request, object state)
        {
            if (!(state is AdminVesselJoin plan) || plan.Operation != request.OperationId || plan.Run != request.RunId ||
                !AdminJoinSource(s) || plan.Source != SupportFence(s) ||
                !Database.Vessels.TryGetValue(plan.Vessel, out var v) || !AdminJoinDestination(s, v) ||
                v.Generation != plan.Generation || v.BoatIndex != plan.Boat)
                return new AdminWorkbenchReply(AdminWorkbenchCode.Conflict, "Source or vessel changed. Refresh and review again.");

            BeginVesselJoin(s, v, CurrentLogicMs(), plan);
            if (!ReferenceEquals(s.PendingAdminVesselJoin, plan))
                return new AdminWorkbenchReply(AdminWorkbenchCode.Conflict, "Vessel join cancelled during staging.");
            return new AdminWorkbenchReply(AdminWorkbenchCode.Pending, "Waiting for deck arrival on vessel #" + plan.Boat + ".");
        }

        // Only this operator's reviewed crossing may use a different crew's public vessel.
        // A normal crew request never acquires an admin plan, even for an operator.
        private bool AdminVesselJoinCurrent(WorldClientSession s, VesselRecord v)
        {
            var plan = s.PendingAdminVesselJoin;
            return plan != null && plan.Vessel == v.VesselId && plan.Boat == v.BoatIndex && plan.Generation == v.Generation &&
                plan.Subscription == s.SubscriptionId && plan.Join.Equals(s.ScopedJoin) &&
                plan.Acl == Identity.WorkbenchAclRevision && _adminWorkbench?.IsCurrentWorkbenchRun(plan.Run) == true &&
                SupportOperator(s) && AdminJoinDestination(s, v);
        }

        private void FinishAdminVesselJoin(WorldClientSession s, bool landed)
        {
            var plan = s.PendingAdminVesselJoin;
            if (plan == null) return;
            s.PendingAdminVesselJoin = null;
            _adminWorkbench?.TryResolvePending(plan.Run, plan.Operation, s, AdminRosterWire.TeleportToVessel,
                ClockMs, ResolveWorkbenchRole(s), WorkbenchLabActive(), Identity.WorkbenchAclRevision,
                landed ? new AdminWorkbenchReply(AdminWorkbenchCode.Applied, "Boarded vessel #" + plan.Boat + ".")
                       : new AdminWorkbenchReply(AdminWorkbenchCode.Conflict, "Vessel join cancelled."));
        }
    }
}
