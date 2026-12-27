using System;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Sync;

internal static class OfficeWageTests
{
    internal static OfficeWagesRequest Current;
    internal static int Treasury;
    internal static int Payments, ResumedMidnight;
    internal static readonly System.Collections.Generic.List<string> Resumed = new System.Collections.Generic.List<string>();

    internal static void Run()
    {
        var data = new NewOffice { treasuryRegions = 1, treasury = new[] { 50 }, earned = new[] { 120 } };
        NewWorld.State.office = data;
        Current = new OfficeWagesRequest(110, 30, 25, 50, 1);
        Treasury = 49;
        var sync = new OfficeStateSync();
        SessionGateway.Authority = false;
        SessionGateway.OfficeWageSent = null;
        if (sync.RequestPayWages(110) != "Ask the economy host to cover the treasury shortfall." ||
            SessionGateway.OfficeWageSent != null)
            throw new Exception("Client without receipts may not forward a wallet-funded debt");

        Treasury = 50;
        sync.RequestPayWages(110);
        var msg = SessionGateway.OfficeWageSent;
        if (!OfficeWagesRequest.TryRead(msg, out _)) throw new Exception("Client without receipts did not send its current debt");
        SessionGateway.Authority = true;
        sync.ReceivePayWages(msg, null);
        if (Payments != 0) throw new Exception("Untrusted sender cannot charge an office");

        SessionGateway.TrustedServerOfficeWages = true;
        SessionGateway.Sent = null;
        sync.ReceivePayWages(msg, null);
        sync.ReceivePayWages(msg, null);
        if (Payments != 1 || Treasury != 0 || data.treasury[0] != 0 || SessionGateway.Sent == null ||
            !Equal(SessionGateway.Sent.Data, EconomyOverhaulCompat.ReadOffice()))
            throw new Exception("Server-forwarded debt must settle once and publish immediately");

        SessionGateway.TrustedServerOfficeWages = false;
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
        Console.WriteLine("Office wages: Server forwarding, replay, sender validation, rejected baselines and immediate publication");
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
        RunDeferred(sync, office);
        Console.WriteLine("Dedicated wage receipts: peer validation, staged treasury, matching result and deferred midnight passed");
    }

    // Everything of EO that spends the treasury waits for the receipt, then runs in EO's own order.
    private static void RunDeferred(OfficeStateSync sync, NewOffice office)
    {
        void Stage(out Guid ticket, out byte[] candidate)
        {
            sync.Clear();
            Resumed.Clear();
            office.treasury[0] = 50;
            Treasury = 50;
            Current = new OfficeWagesRequest(110, 31, 32, 50, 1); // a debt made this midnight
            if (!OfficeWagesRequest.TryRead(Current.Encode(), out _) ||
                OfficeWagesRequest.TryRead(new OfficeWagesRequest(110, 31, 33, 50, 1).Encode(), out _))
                throw new Exception("EO writes the first unpaid day plus one, and never more");
            sync.Tick();
            ticket = Guid.NewGuid();
            sync.ReceiveWagesReceipt(OfficeWagesReceipt.Request(ticket, Current), null);
            if (!sync.OfficeWagesPending ||
                !OfficeWagesReceipt.TryProposal(SessionGateway.OfficeWageSent, out _, out _, out candidate))
                throw new Exception("A debt made this midnight must be payable by receipt");
        }

        sync.Clear();
        if (sync.DeferCouncilMidnight(32) || sync.DeferPayOwed(0)) throw new Exception("Nothing waits without a receipt");

        Stage(out var token, out var paid);
        if (!sync.DeferPayOwed(2) || !sync.DeferOfficeMidnight(32) || !sync.DeferCouncilMidnight(32) || !sync.DeferPayOwed(2))
            throw new Exception("The council and debt payments must wait for the receipt");
        if (Resumed.Count != 0) throw new Exception("Deferred work ran before the receipt");
        // The day changed and another office earned money while the server was answering.
        Current = Current.OnDay(32);
        office.treasury[0] = Treasury = 90;
        int payments = Payments;
        sync.ReceiveWagesReceipt(OfficeWagesReceipt.Result(token, OfficeWagesReceipt.Settled, paid), null);
        if (Payments != payments + 1 || office.treasury[0] != 40)
            throw new Exception("A receipt settled over midnight must keep the income received meanwhile");
        if (string.Join(", ", Resumed) != "owed 2, office 32, council 32")
            throw new Exception("Deferred work must run once in EO's order: " + string.Join(", ", Resumed));

        Stage(out token, out _);
        sync.DeferCouncilMidnight(33);
        sync.ReceiveWagesReceipt(OfficeWagesReceipt.Result(token, OfficeWagesReceipt.Refused), null);
        if (string.Join(", ", Resumed) != "council 33") throw new Exception("A refusal must also resume the council");

        Stage(out _, out _);
        sync.DeferCouncilMidnight(34);
        SessionGateway.Authority = false;
        sync.OnEconomyAuthorityChanged(false);
        SessionGateway.Authority = true;
        sync.OnEconomyAuthorityChanged(true);
        sync.Tick();
        if (Resumed.Count != 0) throw new Exception("The next authority owns the midnight of a player who lost the role");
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
        internal static bool TrustedServerOfficeWages, OfficeReceiptsEnabled;
        internal static WorldAdminEnvelopeMsg OfficeWageSent;
        internal static bool IsServerPushInDedicated(NetPeer peer) => TrustedServerOfficeWages;
        internal static bool SendOfficeWages(WorldAdminEnvelopeMsg msg) { OfficeWageSent = msg; return true; }
        internal static void Send(WorldAdminEnvelopeMsg msg, DeliveryMethod method) => OfficeWageSent = msg;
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

        internal static bool PayOfficeWages(OfficeWagesRequest request, bool settled = false)
        {
            if (!(settled ? request.OnDay(OfficeWageTests.Current.Day) : request).CanPay(OfficeWageTests.Current, OfficeWageTests.Treasury)) return false;
            OfficeWageTests.Payments++;
            OfficeWageTests.Treasury -= request.Amount;
            NewWorld.State.office.treasury[0] -= request.Amount;
            OfficeWageTests.Current = default;
            return true;
        }

        private static int[] ReadOfficeWageRouting(object office, int regions) => null;

        internal static void ResumeOfficeMidnight(int day)
        {
            OfficeWageTests.ResumedMidnight = day;
            OfficeWageTests.Resumed.Add("office " + day);
        }
        internal static void ResumeCouncilMidnight(int day) => OfficeWageTests.Resumed.Add("council " + day);
        internal static void ResumePayOwed(int region) => OfficeWageTests.Resumed.Add("owed " + region);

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

    }
}
