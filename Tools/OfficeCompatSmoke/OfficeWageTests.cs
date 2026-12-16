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
    internal static int Payments;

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
    internal enum WorldAdminSubType : ushort { EconomyOfficePayWages = 150 }

    internal sealed class WorldAdminEnvelopeMsg
    {
        internal ushort SubType;
        internal byte[] Payload;
    }

    internal static class EconomyStateMsg { internal const int MaxClassicFeeAccounts = 8; }

    internal static partial class SessionGateway
    {
        internal static bool ModeClassic, TrustedServerOfficeWages;
        internal static WorldAdminEnvelopeMsg OfficeWageSent;
        internal static bool IsP2PClientOrDedicated(CoopNet net) => true;
        internal static bool IsServerPushInDedicated(CoopNet net, NetPeer peer) => TrustedServerOfficeWages;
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

        internal static bool NearOffice(int house, UnityEngine.Transform sender) => OfficeWageTests.Near;
    }
}
