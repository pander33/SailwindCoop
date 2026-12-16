using System;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Sync;

internal static class OfficeWageTests
{
    internal static OfficeWagesRequest Current;
    internal static int Treasury;
    internal static uint AvatarId;
    internal static bool Near;
    internal static int Payments, ResumedMidnight;

    internal static void Run()
    {
        var data = new NewOffice { treasuryRegions = 1, treasury = new[] { 50 }, earned = new[] { 120 } };
        NewWorld.State.office = data;
        Current = new OfficeWagesRequest(110, 30, 25, 50, 1);
        Treasury = 49;
        var sync = new OfficeStateSync(new CoopNet());
        SessionGateway.Authority = false;
        SessionGateway.ModeClassic = true;
        SessionGateway.OfficeWageSent = null;
        if (sync.RequestPayWages(110) != "Ask the economy host to cover the treasury shortfall." ||
            SessionGateway.OfficeWageSent != null)
            throw new Exception("Classic UI may not forward a wallet-funded debt");

        Treasury = 50;
        sync.RequestPayWages(110);
        var msg = SessionGateway.OfficeWageSent;
        if (!OfficeWagesRequest.TryRead(msg, out _)) throw new Exception("Classic UI did not send its current debt");
        SessionGateway.Authority = true;
        sync.ReceivePayWages(msg, null);
        if (Payments != 0) throw new Exception("An unplaced Classic guest cannot charge an office");
        AvatarId = 7;
        sync.ReceivePayWages(msg, null);
        if (Payments != 0) throw new Exception("A distant Classic guest cannot charge an office");

        Near = true;
        SessionGateway.Sent = null;
        sync.ReceivePayWages(msg, null);
        sync.ReceivePayWages(msg, null);
        if (Payments != 1 || Treasury != 0 || data.treasury[0] != 0 || SessionGateway.Sent == null ||
            !Equal(SessionGateway.Sent.Data, EconomyOverhaulCompat.ReadOffice()))
            throw new Exception("The nearby Classic guest's debt must settle once and publish immediately");

        SessionGateway.ModeClassic = false;
        Current = new OfficeWagesRequest(110, 31, 31, 50, 1);
        Treasury = 50;
        data.treasury[0] = 50;
        byte[] payable = EconomyOverhaulCompat.ReadOffice();
        data.treasury[0] = 130; // stale local copy
        QueueBaseline(sync, payable);
        SessionGateway.Sent = null;
        sync.ReceivePayWages(Current.Encode(), null);
        if (Payments != 1 || data.treasury[0] != 130 || SessionGateway.Sent != null)
            throw new Exception("Untrusted Dedicated forward must not apply the queued baseline");
        SessionGateway.TrustedServerOfficeWages = true;
        sync.ReceivePayWages(Current.Encode(), null);
        if (Payments != 2 || Treasury != 0 || data.treasury[0] != 0 || SessionGateway.Sent == null ||
            !Equal(SessionGateway.Sent.Data, EconomyOverhaulCompat.ReadOffice()))
            throw new Exception("Trusted Dedicated payment must apply pending state and publish without waiting for Tick");

        Current = new OfficeWagesRequest(110, 32, 32, 50, 1);
        Treasury = 50;
        data.treasury[0] = 130;
        var corrupt = (byte[])payable.Clone();
        corrupt[0] = 255; // unsupported wire version
        QueueBaseline(sync, corrupt);
        SessionGateway.Sent = null;
        sync.ReceivePayWages(Current.Encode(), null);
        sync.ReceivePayWages(Current.Encode(), null);
        sync.Tick();
        if (Payments != 2 || data.treasury[0] != 130 || SessionGateway.Sent != null)
            throw new Exception("Rejected baseline must not permit settlement or republishment of stale state");
        QueueBaseline(sync, payable);
        sync.ReceivePayWages(Current.Encode(), null);
        if (Payments != 3 || Treasury != 0 || SessionGateway.Sent == null)
            throw new Exception("A newer valid baseline must restore office actions");
        Console.WriteLine("Office wages: Classic proximity and replay; Dedicated sender validation, rejected baselines and immediate publication");
        RunReceipts(sync, data);
    }

    private static void RunReceipts(OfficeStateSync sync, NewOffice office)
    {
        sync.Clear();
        SessionGateway.OfficeReceiptsEnabled = true;
        SessionGateway.TrustedServerOfficeWages = true;
        SessionGateway.Authority = true;
        office.treasury[0] = 50;
        Current = new OfficeWagesRequest(110, 31, 31, 50, 1);
        Treasury = 50;
        sync.Tick(); // send canonical basis before the request
        var token = Guid.NewGuid();
        var order = OfficeWagesReceipt.Request(token, Current);
        SessionGateway.OfficeWageSent = null;
        SessionGateway.TrustedServerOfficeWages = false;
        sync.ReceiveWagesReceipt(order, null);
        if (SessionGateway.OfficeWageSent != null || office.treasury[0] != 50)
            throw new Exception("Untrusted Dedicated order must not stage EO wages");

        SessionGateway.TrustedServerOfficeWages = true;
        sync.ReceiveWagesReceipt(order, null);
        if (!OfficeWagesReceipt.TryProposal(SessionGateway.OfficeWageSent, out Guid routed, out _, out var candidate) ||
            routed != token || !sync.OfficeWagesPending || office.treasury[0] != 50)
            throw new Exception("Wage proposal is correlated and does not change the live treasury");
        if (!sync.DeferOfficeMidnight(32)) throw new Exception("Hold office midnight only while a ticket is in flight");

        sync.ReceiveWagesReceipt(OfficeWagesReceipt.Result(Guid.NewGuid(), OfficeWagesReceipt.Settled, candidate), null);
        if (!sync.OfficeWagesPending || office.treasury[0] != 50)
            throw new Exception("An unrelated acknowledgment cannot resolve the native preview");
        sync.ReceiveWagesReceipt(OfficeWagesReceipt.Result(token, OfficeWagesReceipt.Refused), null);
        if (sync.OfficeWagesPending || office.treasury[0] != 50 || ResumedMidnight != 32)
            throw new Exception("A denied wage does not mutate live treasury and resumes deferred midnight");

        token = Guid.NewGuid();
        sync.ReceiveWagesReceipt(OfficeWagesReceipt.Request(token, Current), null);
        sync.ReceiveWagesReceipt(OfficeWagesReceipt.Result(token, OfficeWagesReceipt.Settled, candidate), null);
        if (sync.OfficeWagesPending || office.treasury[0] != 0)
            throw new Exception("Only the authenticated matching receipt applies the approved office state");
        Console.WriteLine("Dedicated wage receipts: peer validation, staged treasury, matching result and deferred midnight passed");
    }

    private static void QueueBaseline(OfficeStateSync sync, byte[] snapshot)
    {
        SessionGateway.Authority = false;
        GameState.currentlyLoading = true;
        sync.Receive(new OfficeStateMsg { Data = snapshot });
        GameState.currentlyLoading = false;
        SessionGateway.Authority = true;
        sync.OnEconomyAuthorityChanged(true);
    }

    private static bool Equal(byte[] a, byte[] b) => a != null && b != null && a.AsSpan().SequenceEqual(b);
}

internal sealed class NotificationUi
{
    internal static NotificationUi instance = new NotificationUi();
    internal void ShowNotification(string text) { }
}

namespace UnityEngine
{
    internal sealed class Transform { }
}

namespace SailwindCoop.Runtime
{
    internal sealed class CoopBehaviour
    {
        internal static CoopBehaviour Instance { get; } = new CoopBehaviour();
        internal PlayerView Players { get; } = new PlayerView();

        internal sealed class PlayerView
        {
            internal bool IsRemoteAvatarPlaced(uint actor) => actor == OfficeWageTests.AvatarId;
            internal bool TryGetModPlayerInfo(uint actor, out UnityEngine.Transform avatar, out ushort boat, out int layer)
            {
                avatar = new UnityEngine.Transform(); boat = 0; layer = 0; return true;
            }
        }
    }
}

namespace SailwindCoop.Net
{
    internal enum WorldAdminSubType : ushort
    {
        EconomyOfficePayWages = 150, EconomyOfficeWagesOrder = 152, EconomyOfficeWagesProposal = 153, EconomyOfficeWagesResult = 154,
    }

    internal sealed class WorldAdminEnvelopeMsg
    {
        internal ushort SubType;
        internal byte[] Payload;
    }

    internal static class EconomyStateMsg { internal const int MaxClassicFeeAccounts = 8; }

    internal static partial class SessionGateway
    {
        internal static bool ModeClassic, TrustedServerOfficeWages, OfficeReceiptsEnabled;
        internal static WorldAdminEnvelopeMsg OfficeWageSent;
        internal static bool IsP2PClientOrDedicated(CoopNet net) => true;
        internal static bool IsServerPushInDedicated(CoopNet net, NetPeer peer) => TrustedServerOfficeWages;
        internal static bool SendOfficeWages(WorldAdminEnvelopeMsg msg) { OfficeWageSent = msg; return true; }
        internal static void Send(CoopNet net, WorldAdminEnvelopeMsg msg, DeliveryMethod method) => OfficeWageSent = msg;
    }
}

namespace SailwindCoop.Sync
{
    internal static partial class EconomyOverhaulCompat
    {
        internal static bool TryOfficeDebt(int house, out OfficeWagesRequest debt, out int funds)
        {
            debt = OfficeWageTests.Current;
            funds = OfficeWageTests.Treasury;
            return house == debt.House && debt.Valid;
        }

        internal static bool PayOfficeWages(OfficeWagesRequest request)
        {
            if (!request.CanPay(OfficeWageTests.Current, OfficeWageTests.Treasury)) return false;
            OfficeWageTests.Payments++;
            OfficeWageTests.Treasury -= request.Amount;
            NewWorld.State.office.treasury[0] -= request.Amount;
            OfficeWageTests.Current = default;
            return true;
        }

        private static int[] ReadOfficeWageRouting(object office, int regions) => null;

        internal static void ResumeOfficeMidnight(int day) => OfficeWageTests.ResumedMidnight = day;

        internal static bool TryStageOfficeWages(OfficeWagesRequest request, out byte[] basis, out byte[] candidate)
        {
            basis = candidate = null;
            if (!request.CanPay(OfficeWageTests.Current, OfficeWageTests.Treasury)) return false;
            basis = ReadOffice();
            var office = NewWorld.State.office;
            office.treasury[0] -= request.Amount;
            candidate = ReadOffice();
            office.treasury[0] += request.Amount;
            return true;
        }

        internal static bool NearOffice(int house, UnityEngine.Transform sender) => OfficeWageTests.Near;
    }
}
