using System;
using LiteNetLib.Utils;

namespace SailwindCoop.Net
{
    // Dedicated-only. Classic and legacy request/response semantics never change.
    internal static class OfficeWagesReceipt
    {
        internal const ModFeatures Feature = ModFeatures.EconomyOfficeReceipts124;
        internal const int DigestBytes = 32;
        internal const string TreasuryRoutingField = "wageTreasuryRoutingV1";
        internal const byte Settled = 1, Refused = 2, Busy = 3;

        internal static WorldAdminEnvelopeMsg Request(Guid id, OfficeWagesRequest debt) =>
            Pack(WorldAdminSubType.EconomyOfficeWagesOrder, id, debt.Encode().Payload);

        internal static WorldAdminEnvelopeMsg Proposal(Guid id, byte[] basis, byte[] state)
        {
            if (basis == null || state == null) return Pack(WorldAdminSubType.EconomyOfficeWagesProposal, id, Array.Empty<byte>());
            var w = new NetDataWriter();
            w.Put(basis);
            w.Put(state);
            return Pack(WorldAdminSubType.EconomyOfficeWagesProposal, id, w.CopyData());
        }

        internal static WorldAdminEnvelopeMsg Result(Guid id, byte status, byte[] state = null)
        {
            var w = new NetDataWriter();
            w.Put(status);
            if (state != null) w.Put(state);
            return Pack(WorldAdminSubType.EconomyOfficeWagesResult, id, w.CopyData());
        }

        internal static bool TryOrder(WorldAdminEnvelopeMsg msg, out Guid id, out OfficeWagesRequest debt)
        {
            debt = default;
            return TryBody(msg, WorldAdminSubType.EconomyOfficeWagesOrder, 18, 18, out id, out var r) &&
                OfficeWagesRequest.TryRead(new WorldAdminEnvelopeMsg
                {
                    SubType = (ushort)WorldAdminSubType.EconomyOfficePayWages,
                    Payload = r.GetRemainingBytes()
                }, out debt);
        }

        internal static bool TryProposal(WorldAdminEnvelopeMsg msg, out Guid id, out byte[] basis, out byte[] state)
        {
            basis = state = null;
            if (!TryBody(msg, WorldAdminSubType.EconomyOfficeWagesProposal, 0,
                DigestBytes + OfficeStateMsg.MaxBytes, out id, out var r)) return false;
            if (r.AvailableBytes == 0) return true; // trusted authority refused the quote
            if (r.AvailableBytes <= DigestBytes) return false;
            basis = new byte[DigestBytes];
            r.GetBytes(basis, basis.Length);
            state = r.GetRemainingBytes();
            return true;
        }

        internal static bool TryResult(WorldAdminEnvelopeMsg msg, out Guid id, out byte status, out byte[] state)
        {
            state = null;
            status = 0;
            if (!TryBody(msg, WorldAdminSubType.EconomyOfficeWagesResult, 1, 1 + OfficeStateMsg.MaxBytes, out id, out var r))
                return false;
            status = r.GetByte();
            if (status != Settled && status != Refused && status != Busy || status != Settled && r.AvailableBytes != 0)
                return false;
            if (r.AvailableBytes > 0) state = r.GetRemainingBytes();
            return true;
        }

        private static WorldAdminEnvelopeMsg Pack(WorldAdminSubType kind, Guid id, byte[] body)
        {
            var w = new NetDataWriter();
            w.Put(id.ToByteArray());
            w.Put(body);
            return new WorldAdminEnvelopeMsg { SubType = (ushort)kind, Payload = w.CopyData() };
        }

        private static bool TryBody(WorldAdminEnvelopeMsg msg, WorldAdminSubType kind, int min, int max,
            out Guid id, out NetDataReader reader)
        {
            id = Guid.Empty;
            reader = null;
            if (msg == null || msg.SubType != (ushort)kind || msg.Payload == null ||
                msg.Payload.Length < 16 + min || msg.Payload.Length > 16 + max) return false;
            reader = new NetDataReader(msg.Payload);
            var bytes = new byte[16];
            reader.GetBytes(bytes, bytes.Length);
            id = new Guid(bytes);
            return id != Guid.Empty;
        }
    }
}