using System;
using System.IO;
using LiteNetLib.Utils;
using UnityEngine;

namespace SailwindCoop.Net
{
    internal enum NativeRescueRequest : byte { Prepare = 1, Confirm, Status, Pose, Character, Applied }
    internal enum NativeRescueResult : byte { Prepared = 1, Committed, Refused, Unknown, Uncertain }
    internal enum NativeRescueOutcome : byte { ShoreOnly = 1, VesselAndShore, ShoreOnlyOccupied }

    /// <summary>Dedicated rescue v2 uses old envelope framing. Only negotiated peers see these subtypes.</summary>
    internal static class NativeRescueWire
    {
        internal const ushort RequestSubtype = 209;
        internal const ushort ReplySubtype = 210;
        internal const byte Version = 2;
        private const int ControlHeader = 2 + sizeof(ulong) + 16;
        private const int StreamHeader = 2 + sizeof(ulong) * 2 + sizeof(uint);
        internal const int ResultBytes = 88;
        private const int MaxBodyBytes = 192;
        internal const int MaxEnvelopeBytes = MaxBodyBytes + sizeof(ushort) + sizeof(int);

        internal sealed class RequestBody
        {
            internal NativeRescueRequest Kind;
            internal ulong Epoch, AppliedOperation;
            internal uint Sequence;
            internal Guid Id, Vessel;
            internal ushort Boat;
            internal uint Generation;
            internal INetMessage Sample;
        }

        internal sealed class ReplyBody
        {
            internal NativeRescueRequest Kind;
            internal NativeRescueResult Status;
            internal ulong Epoch, Operation;
            internal Guid Id, Ticket;
            internal bool CanProject;
            internal ResultBody Result;
            internal WalletStateMsg Wallet;
        }

        internal sealed class ResultBody
        {
            internal NativeRescueOutcome Outcome;
            internal short Port;
            internal Vector3 Pos;
            internal Quaternion Rot;
            internal Guid Vessel;
            internal ushort Boat;
            internal uint Generation;
            internal byte Account, Percentage;
            internal readonly int[] Debits = new int[4];
            internal readonly int[] Balances = new int[4];
        }

        internal static bool IsEnvelope(ushort subtype) => subtype == RequestSubtype || subtype == ReplySubtype;

        internal static BubbleControlEnvelopeMsg Request(NativeRescueRequest kind, ulong epoch, Guid id,
            Guid vessel = default, ushort boat = 0, uint generation = 0, ulong appliedOperation = 0)
        {
            var w = new NetDataWriter();
            w.Put(Version); w.Put((byte)kind); w.Put(epoch); PutGuid(w, id);
            if (kind == NativeRescueRequest.Prepare) { PutGuid(w, vessel); w.Put(boat); w.Put(generation); }
            if (kind == NativeRescueRequest.Applied) w.Put(appliedOperation);
            return Envelope(RequestSubtype, w);
        }

        internal static BubbleControlEnvelopeMsg Sample(ulong epoch, ulong appliedOperation, uint sequence, INetMessage value)
        {
            var w = new NetDataWriter();
            w.Put(Version);
            w.Put((byte)(value is PlayerStateMsg ? NativeRescueRequest.Pose : NativeRescueRequest.Character));
            w.Put(epoch); w.Put(appliedOperation); w.Put(sequence);
            value.Serialize(w);
            return Envelope(RequestSubtype, w);
        }

        internal static bool TryRequest(BubbleControlEnvelopeMsg envelope, out RequestBody value)
        {
            value = null;
            byte[] data = envelope?.Payload;
            if (envelope?.SubType != RequestSubtype || data == null || data.Length < StreamHeader || data.Length > MaxBodyBytes)
                return false;
            try
            {
                var r = new NetDataReader(data);
                if (r.GetByte() != Version) return false;
                var kind = (NativeRescueRequest)r.GetByte();
                ulong epoch = r.GetULong();
                if (epoch == 0) return false;
                var parsed = new RequestBody { Kind = kind, Epoch = epoch };
                switch (kind)
                {
                    case NativeRescueRequest.Prepare:
                    case NativeRescueRequest.Confirm:
                    case NativeRescueRequest.Status:
                    case NativeRescueRequest.Applied:
                        int extra = kind == NativeRescueRequest.Prepare ? 22 : kind == NativeRescueRequest.Applied ? 8 : 0;
                        if (data.Length != ControlHeader + extra) return false;
                        parsed.Id = GetGuid(r);
                        if (parsed.Id == Guid.Empty) return false;
                        if (kind == NativeRescueRequest.Prepare)
                        {
                            parsed.Vessel = GetGuid(r); parsed.Boat = r.GetUShort(); parsed.Generation = r.GetUInt();
                            if (parsed.Vessel == Guid.Empty ? parsed.Boat != 0 || parsed.Generation != 0 :
                                parsed.Boat == 0 || parsed.Boat == ushort.MaxValue || parsed.Generation == 0) return false;
                        }
                        if (kind == NativeRescueRequest.Applied)
                        {
                            parsed.AppliedOperation = r.GetULong();
                            if (parsed.AppliedOperation == 0) return false;
                        }
                        break;
                    case NativeRescueRequest.Pose:
                    case NativeRescueRequest.Character:
                        parsed.AppliedOperation = r.GetULong(); parsed.Sequence = r.GetUInt();
                        if (parsed.Sequence == 0) return false;
                        parsed.Sample = Protocol.ReadBody(kind == NativeRescueRequest.Pose ? MsgType.PlayerState : MsgType.PlayerCharacterState, r);
                        if (parsed.Sample == null || r.AvailableBytes != 0) return false;
                        if (parsed.Sample is PlayerStateMsg s && (s.Frame != CoordFrame.World && s.Frame != CoordFrame.Boat || s.Tick < 0))
                            return false;
                        break;
                    default: return false;
                }
                value = parsed;
                return true;
            }
            catch (Exception e) when (IsReadFailure(e)) { return false; }
        }

        internal static BubbleControlEnvelopeMsg Reply(NativeRescueRequest kind, NativeRescueResult status, ulong epoch,
            Guid id, Guid ticket = default, ulong operation = 0, byte[] result = null, WalletStateMsg wallet = null)
        {
            var w = new NetDataWriter();
            w.Put(Version); w.Put((byte)kind); w.Put(epoch); PutGuid(w, id); w.Put((byte)status);
            if (status == NativeRescueResult.Prepared) PutGuid(w, ticket);
            if (status == NativeRescueResult.Committed)
            {
                if (result == null || result.Length != ResultBytes) throw new InvalidDataException("Invalid rescue v2 receipt.");
                w.Put(operation); w.Put(wallet != null); w.Put(result);
                if (wallet != null)
                {
                    if (wallet.Currency == null || wallet.Currency.Length != 4 || wallet.AckSeq > 0x7fffffffu)
                        throw new InvalidDataException("Invalid operation-bound wallet.");
                    w.Put(wallet.Shared); w.Put(wallet.AckSeq);
                    for (int i = 0; i < wallet.Currency.Length; i++) w.Put(wallet.Currency[i]);
                }
            }
            return Envelope(ReplySubtype, w);
        }

        internal static bool TryReply(BubbleControlEnvelopeMsg envelope, out ReplyBody value)
        {
            value = null;
            byte[] data = envelope?.Payload;
            if (envelope?.SubType != ReplySubtype || data == null || data.Length < ControlHeader + 1 || data.Length > MaxBodyBytes)
                return false;
            try
            {
                var r = new NetDataReader(data);
                if (r.GetByte() != Version) return false;
                var parsed = new ReplyBody { Kind = (NativeRescueRequest)r.GetByte(), Epoch = r.GetULong(), Id = GetGuid(r),
                    Status = (NativeRescueResult)r.GetByte() };
                if (parsed.Epoch == 0 || parsed.Id == Guid.Empty || parsed.Kind < NativeRescueRequest.Prepare ||
                    parsed.Kind > NativeRescueRequest.Status) return false;
                switch (parsed.Status)
                {
                    case NativeRescueResult.Prepared:
                        if (parsed.Kind != NativeRescueRequest.Prepare || r.AvailableBytes != 16) return false;
                        parsed.Ticket = GetGuid(r);
                        if (parsed.Ticket == Guid.Empty) return false;
                        break;
                    case NativeRescueResult.Committed:
                        if (parsed.Kind == NativeRescueRequest.Prepare || r.AvailableBytes < sizeof(ulong) + 1 + ResultBytes) return false;
                        parsed.Operation = r.GetULong(); parsed.CanProject = r.GetBool();
                        if (parsed.Operation == 0 || !TryResult(ReadBytes(r, ResultBytes), out parsed.Result)) return false;
                        if (parsed.CanProject)
                        {
                            if (r.AvailableBytes != 1 + sizeof(uint) + 4 * sizeof(int)) return false;
                            var wallet = new WalletStateMsg { Shared = r.GetBool(), AckSeq = r.GetUInt(), Currency = new int[4] };
                            if (wallet.AckSeq > 0x7fffffffu || wallet.Shared != (parsed.Result.Account == 2)) return false;
                            for (int i = 0; i < wallet.Currency.Length; i++)
                            {
                                wallet.Currency[i] = r.GetInt();
                                if (!wallet.Shared && wallet.Currency[i] != parsed.Result.Balances[i]) return false;
                            }
                            parsed.Wallet = wallet;
                        }
                        break;
                    case NativeRescueResult.Refused:
                    case NativeRescueResult.Unknown:
                    case NativeRescueResult.Uncertain:
                        break;
                    default: return false;
                }
                if (r.AvailableBytes != 0) return false;
                value = parsed;
                return true;
            }
            catch (Exception e) when (IsReadFailure(e)) { return false; }
        }

        internal static bool TryResult(byte[] data, out ResultBody body)
        {
            body = null;
            if (data == null || data.Length != ResultBytes) return false;
            try
            {
                var r = new NetDataReader(data);
                if (r.GetByte() != Version) return false;
                var p = new ResultBody
                {
                    Outcome = (NativeRescueOutcome)r.GetByte(), Port = r.GetShort(), Pos = r.GetVector3(),
                    Vessel = GetGuid(r), Boat = r.GetUShort(), Generation = r.GetUInt(), Rot = r.GetQuaternion(),
                    Account = r.GetByte(), Percentage = r.GetByte(),
                };
                if (p.Port < 0 || p.Port > 63 || !Finite(p.Pos.x) || !Finite(p.Pos.y) || !Finite(p.Pos.z) ||
                    !Finite(p.Rot.x) || !Finite(p.Rot.y) || !Finite(p.Rot.z) || !Finite(p.Rot.w) ||
                    p.Account < 1 || p.Account > 2 || (p.Percentage != 5 && p.Percentage != 10 &&
                    p.Percentage != 15 && p.Percentage != 20)) return false;
                if (p.Outcome == NativeRescueOutcome.VesselAndShore)
                {
                    if (p.Vessel == Guid.Empty || p.Boat == 0 || p.Boat == ushort.MaxValue || p.Generation == 0) return false;
                }
                else if (p.Outcome != NativeRescueOutcome.ShoreOnly && p.Outcome != NativeRescueOutcome.ShoreOnlyOccupied ||
                    p.Vessel != Guid.Empty || p.Boat != 0 || p.Generation != 0) return false;
                for (int i = 0; i < p.Debits.Length; i++) p.Debits[i] = r.GetInt();
                for (int i = 0; i < p.Balances.Length; i++) p.Balances[i] = r.GetInt();
                if (r.AvailableBytes != 0) return false;
                body = p;
                return true;
            }
            catch (Exception e) when (IsReadFailure(e)) { return false; }
        }

        private static BubbleControlEnvelopeMsg Envelope(ushort subtype, NetDataWriter w) =>
            new BubbleControlEnvelopeMsg { SubType = subtype, Payload = w.CopyData() };
        private static void PutGuid(NetDataWriter w, Guid g) => w.Put(g.ToByteArray());
        private static Guid GetGuid(NetDataReader r) => new Guid(ReadBytes(r, 16));
        private static byte[] ReadBytes(NetDataReader r, int length) { var bytes = new byte[length]; r.GetBytes(bytes, length); return bytes; }
        private static bool Finite(float v) => !float.IsInfinity(v) && !float.IsNaN(v);
        private static bool IsReadFailure(Exception e) => e is ArgumentException || e is FormatException ||
            e is InvalidOperationException || e is IOException || e is IndexOutOfRangeException || e is OverflowException;
    }
}
