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
        sync.ReceivePayWages(msg, null);
        sync.ReceivePayWages(msg, null);
        if (Payments != 1 || Treasury != 0) throw new Exception("The nearby Classic guest's debt must settle once");

        SessionGateway.ModeClassic = false;
        Current = new OfficeWagesRequest(110, 31, 31, 50, 1);
        Treasury = 50;
        sync.ReceivePayWages(Current.Encode(), null);
        if (Payments != 1) throw new Exception("Dedicated authority must ignore an untrusted forward");
        SessionGateway.TrustedServerOfficeWages = true;
        sync.ReceivePayWages(Current.Encode(), null);
        if (Payments != 2 || Treasury != 0) throw new Exception("Server-stamped forward must use the same treasury-only guard");
        Console.WriteLine("Office wages: Classic proximity and replay; Dedicated server-only execution");
    }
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
            OfficeWageTests.Current = default;
            return true;
        }

        internal static bool NearOffice(int house, UnityEngine.Transform sender) => OfficeWageTests.Near;
    }
}
