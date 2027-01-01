using System;
using System.IO;
using LiteNetLib.Utils;
using UnityEngine;

namespace SailwindCoop.Net
{
    // Dedicated-only. Old MissionAccept packets remain exactly the Classic offer shape.
    internal sealed class CanonicalMissionAcceptRequest
    {
        internal const int MaxCargo = 256;
        internal const int MaxReceiptBytes = 1200;
        private const uint AtomicOfficeTag = 0x314F4D43u; // CMO1, offered by the new server challenge.
        internal bool AtomicOffice;
        internal Guid RequestId, CrewId;
        internal ulong WorldEpoch;
        internal uint JournalRevision;
        internal MissionEntry Offer;
        internal Vector3 DockPosition;
        internal Quaternion DockRotation;

        internal WorldAdminEnvelopeMsg Pack()
        {
            var w = new NetDataWriter();
            BubbleWire.PutGuid(w, RequestId);
            BubbleWire.PutGuid(w, CrewId);
            w.Put(WorldEpoch);
            w.Put(JournalRevision);
            CrewMissionRequestMsg.WriteMissionEntry(w, Offer);
            w.PutVector3(DockPosition);
            w.PutQuaternion(DockRotation);
            if (AtomicOffice) w.Put(AtomicOfficeTag);
            return new WorldAdminEnvelopeMsg
            { SubType = (ushort)WorldAdminSubType.CanonicalMissionAcceptV1, Payload = w.CopyData() };
        }

        internal static bool TryRead(WorldAdminEnvelopeMsg envelope, out CanonicalMissionAcceptRequest request)
        {
            request = null;
            if (envelope?.SubType != (ushort)WorldAdminSubType.CanonicalMissionAcceptV1 ||
                envelope.Payload == null || envelope.Payload.Length < 64 || envelope.Payload.Length > 768)
                return false;
            try
            {
                var r = new NetDataReader(envelope.Payload);
                var value = new CanonicalMissionAcceptRequest
                {
                    RequestId = BubbleWire.ReadGuid(r), CrewId = BubbleWire.ReadGuid(r),
                    WorldEpoch = r.GetULong(), JournalRevision = r.GetUInt(),
                    Offer = CrewMissionRequestMsg.ReadMissionEntry(r),
                    DockPosition = r.GetVector3(), DockRotation = r.GetQuaternion(),
                };
                if (r.AvailableBytes == sizeof(uint) && r.PeekUInt() == AtomicOfficeTag)
                    value.AtomicOffice = r.GetUInt() == AtomicOfficeTag;
                if (r.AvailableBytes != 0 || value.RequestId == Guid.Empty || value.CrewId == Guid.Empty ||
                    value.WorldEpoch == 0) return false;
                request = value;
                return true;
            }
            catch (Exception ex) when (ex is InvalidDataException || ex is ArgumentException ||
                ex is IndexOutOfRangeException || ex is InvalidOperationException)
            { return false; }
        }

        internal static WorldAdminEnvelopeMsg PackReceipt(OperationReceiptMsg receipt)
        {
            var w = new NetDataWriter();
            receipt.Serialize(w);
            return new WorldAdminEnvelopeMsg
            { SubType = (ushort)WorldAdminSubType.CanonicalMissionAcceptResultV1, Payload = w.CopyData() };
        }

        internal static bool TryReadReceipt(WorldAdminEnvelopeMsg envelope, out OperationReceiptMsg receipt)
        {
            receipt = null;
            if (envelope?.SubType != (ushort)WorldAdminSubType.CanonicalMissionAcceptResultV1 ||
                envelope.Payload == null || envelope.Payload.Length < 33 || envelope.Payload.Length > MaxReceiptBytes)
                return false;
            try
            {
                var r = new NetDataReader(envelope.Payload);
                var value = new OperationReceiptMsg();
                value.Deserialize(r);
                if (r.AvailableBytes != 0 || value.Status > (byte)OperationReceiptStatus.Conflict ||
                    value.ClientRequestGuid == Guid.Empty) return false;
                receipt = value;
                return true;
            }
            catch (Exception ex) when (ex is InvalidDataException || ex is ArgumentException ||
                ex is IndexOutOfRangeException || ex is InvalidOperationException)
            { return false; }
        }

        internal static byte[] EncodeAccepted(Guid crew, Guid generation, byte slot, uint[] ids, bool atomicOffice = false)
        {
            var w = new NetDataWriter();
            w.Put(atomicOffice ? 0x32414D43u : 0x31414D43u); // CMA2 proves office debit; CMA1 remains byte-exact.
            BubbleWire.PutGuid(w, crew);
            BubbleWire.PutGuid(w, generation);
            w.Put(slot);
            w.Put((ushort)ids.Length);
            foreach (uint id in ids) w.Put(id);
            return w.CopyData();
        }

        internal static bool TryReadAccepted(byte[] payload, out Guid crew, out Guid generation, out byte slot,
            out uint[] ids) => TryReadAccepted(payload, out crew, out generation, out slot, out ids, out _);

        internal static bool TryReadAccepted(byte[] payload, out Guid crew, out Guid generation, out byte slot,
            out uint[] ids, out bool atomicOffice)
        {
            atomicOffice = false;
            crew = generation = Guid.Empty;
            slot = byte.MaxValue;
            ids = Array.Empty<uint>();
            if (payload == null || payload.Length < 43 || payload.Length > 39 + 4 * MaxCargo) return false;
            var r = new NetDataReader(payload);
            uint tag = r.GetUInt();
            if (tag != 0x31414D43u && tag != 0x32414D43u) return false;
            atomicOffice = tag == 0x32414D43u;
            crew = BubbleWire.ReadGuid(r);
            generation = BubbleWire.ReadGuid(r);
            slot = r.GetByte();
            int count = r.GetUShort();
            if (crew == Guid.Empty || generation == Guid.Empty || slot >= CrewMissionStateMsg.MaxMissions ||
                count == 0 || count > MaxCargo || r.AvailableBytes != count * sizeof(uint)) return false;
            ids = new uint[count];
            for (int i = 0; i < count; i++)
            {
                uint id = ids[i] = r.GetUInt();
                if (id == 0 || id > int.MaxValue || (i > 0 && ids[i - 1] >= id)) return false;
            }
            return true;
        }

        internal static Vector3 NativeOffset(Vector3 forward, int index)
            => forward * index + new Vector3(0f, index / 7, -(index / 7) * 7f);
    }
}
