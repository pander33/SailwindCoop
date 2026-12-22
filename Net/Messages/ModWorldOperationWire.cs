using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using LiteNetLib.Utils;
using UnityEngine;

namespace SailwindCoop.Net
{
    // Private payload of a reliable Mod API envelope. Actor and mod identity are never accepted from the payload.
    internal static class ModWorldOperationWire
    {
        internal const ushort RequestId = 0xFB12, ResponseId = 0xFB13;
        internal const uint RegistrationFlag = 0x800u, NegotiatedFlag = 0x800u;
        internal const int Limit = 16, MaxBytes = ModPacketReliableMsg.MaxPayloadBytes;
        private const byte Version = 1, None = 255;

        internal static bool IsOpcode(ushort id) => id == RequestId || id == ResponseId;

        // The recorded receipt of this ID belongs to other terms. Clients compare this exact text; keep it.
        internal const string KeyConflictError = "This request ID was used for different terms.";

        internal sealed class Item
        {
            internal uint Id, Revision;
            internal float? Amount, Health;
        }
        internal sealed class Spawn
        {
            internal int PrefabIndex;
            internal ushort? BoatIndex;
            internal Vector3 Pos;
            internal Quaternion Rot;
            internal float Amount;
        }
        internal sealed class State
        {
            // A non-null index binds state to one newly allocated item in this same transaction.
            internal byte? CreatedIndex;
            internal ModStateWriteOp Write;
        }
        internal sealed class Request
        {
            internal Guid Id;
            // Correlates one send. Explicit status probes use a fresh attempt, not a new operation.
            internal Guid Attempt = Guid.NewGuid();
            internal bool StatusOnly;
            internal uint BubbleEpoch;
            internal Item[] Consumed = Array.Empty<Item>(), Updated = Array.Empty<Item>();
            internal Spawn[] Created = Array.Empty<Spawn>();
            internal State[] States = Array.Empty<State>();
            internal int ChargeRegion = -1, ChargeAmount;
        }
        internal sealed class Reply
        {
            internal Guid Id;
            internal Guid Attempt;
            internal OperationReceiptStatus Status;
            // Durable evidence is an actual recorded terminal decision for this exact intent.
            internal bool Durable;
            internal byte[] Intent = Array.Empty<byte>();
            internal uint[] Created = Array.Empty<uint>();
            internal string Error = "";
        }

        // Revisions of source items and the authority epoch are current-session observations, not the
        // requested effect. State CAS revisions are explicit author-supplied terms and remain in this identity.
        internal static byte[] IntentHash(Request r)
        {
            using (var sha = SHA256.Create()) return sha.ComputeHash(WriteRequest(r, true));
        }
        internal static byte[] Encode(Request r) => WriteRequest(r, false);
        internal static byte[] EncodeJournalRequest(Request r) => WriteRequest(r, false, true);
        private static byte[] WriteRequest(Request r, bool identity, bool journal = false)
        {
            if (r == null || r.Id == Guid.Empty) throw Bad();
            var w = new NetDataWriter();
            w.Put(Version); w.Put((byte)(r.StatusOnly ? 1 : 0)); BubbleWire.PutGuid(w, r.Id); BubbleWire.PutGuid(w, identity || journal ? Guid.Empty : r.Attempt);
            if (r.StatusOnly)
            {
                if (r.BubbleEpoch != 0 || !Empty(r.Consumed) || !Empty(r.Updated) || !Empty(r.Created) ||
                    !Empty(r.States) || r.ChargeRegion != -1 || r.ChargeAmount != 0) throw Bad();
                return w.CopyData();
            }
            if (r.Consumed == null || r.Updated == null || r.Created == null || r.States == null ||
                r.Consumed.Length > Limit || r.Updated.Length > Limit || r.Created.Length > Limit || r.States.Length > Limit ||
                (r.ChargeRegion == -1 ? r.ChargeAmount != 0 : r.ChargeRegion < 0 || r.ChargeRegion >= 4 || r.ChargeAmount <= 0) ||
                r.Consumed.Length + r.Updated.Length + r.Created.Length + r.States.Length == 0 && r.ChargeAmount == 0) throw Bad();
            w.Put(identity ? 0u : r.BubbleEpoch);
            w.Put((byte)(r.ChargeRegion < 0 ? None : r.ChargeRegion)); w.Put(r.ChargeAmount);
            var ids = new HashSet<uint>();
            PutItems(w, r.Consumed, false, ids, identity);
            PutItems(w, r.Updated, true, ids, identity);
            w.Put((byte)r.Created.Length);
            foreach (var s in r.Created)
            {
                if (s == null || s.PrefabIndex < 0 || !Finite(s.Amount) || s.Amount < 0f ||
                    !ValidCoord(s.Pos.x) || !ValidCoord(s.Pos.y) || !ValidCoord(s.Pos.z) ||
                    !Finite(s.Rot.x) || !Finite(s.Rot.y) || !Finite(s.Rot.z) || !Finite(s.Rot.w)) throw Bad();
                w.Put(s.PrefabIndex); w.Put((byte)(s.BoatIndex.HasValue ? 1 : 0));
                if (s.BoatIndex.HasValue) w.Put(s.BoatIndex.Value);
                w.Put(s.Pos.x); w.Put(s.Pos.y); w.Put(s.Pos.z);
                w.Put(s.Rot.x); w.Put(s.Rot.y); w.Put(s.Rot.z); w.Put(s.Rot.w); w.Put(s.Amount);
            }
            w.Put((byte)r.States.Length);
            foreach (var state in r.States)
            {
                ValidateState(state, r.Created.Length);
                var value = state.Write.Value;
                if (value.Length > MaxBytes - w.Length) throw Bad();
                w.Put(state.CreatedIndex ?? None);
                state.Write.Write(w);
                if (w.Length > MaxBytes) throw Bad();
            }
            return w.CopyData();
        }

        private static bool Empty<T>(T[] a) => a != null && a.Length == 0;
        private static bool Finite(float v) => !float.IsInfinity(v) && !float.IsNaN(v);
        private static bool ValidCoord(float v) => Finite(v) && Math.Abs(v) <= 1e7f;
        private static InvalidDataException Bad() => new InvalidDataException("Invalid mod world operation.");
        private static void ValidateState(State s, int createdCount)
        {
            var op = s?.Write;
            if (op == null || op.Value == null || op.Value.Length > ModStateWriteOp.MaxValueBytes ||
                (byte)op.Scope > (byte)ModStateScope.Scene || (byte)op.WritePolicy > (byte)ModWritePolicy.ScopeAuthorityOnly ||
                (byte)op.Visibility > (byte)ModVisibility.BubbleOnly || ((byte)op.OpFlags & ~7) != 0 ||
                (op.OpFlags & ModStateOpFlags.Persistent) == 0 ||
                (op.OpFlags & ModStateOpFlags.Delete) != 0 && op.Value.Length != 0 ||
                (op.OpFlags & ModStateOpFlags.CheckExpectedRevision) == 0 && op.ExpectedRevision != 0) throw Bad();
            // Reject non-canonical keys before receipt generation: silently dropped fields must not change the intent.
            if (op.Scope == ModStateScope.Player && op.EntityGuid == Guid.Empty ||
                op.EntityGuid != Guid.Empty && op.Scope != ModStateScope.Player && op.Scope != ModStateScope.Vessel ||
                op.Scope == ModStateScope.Vessel && op.EntityGuid != Guid.Empty && op.EntityUInt != 0 ||
                op.Scope != ModStateScope.Item && op.Scope != ModStateScope.Vessel && op.EntityUInt != 0 ||
                op.Scope == ModStateScope.Vessel && op.EntityUInt > ushort.MaxValue ||
                (op.Scope == ModStateScope.Scene ? string.IsNullOrEmpty(op.EntitySceneKey) ||
                    !string.Equals(op.EntitySceneKey, ModIdHasher.SanitizeSceneKey(op.EntitySceneKey), StringComparison.Ordinal)
                    : !string.IsNullOrEmpty(op.EntitySceneKey))) throw Bad();
            if (s.CreatedIndex.HasValue)
            {
                if (s.CreatedIndex.Value >= createdCount || op.Scope != ModStateScope.Item || op.EntityUInt != 0 ||
                    op.OpFlags != ModStateOpFlags.Persistent || op.Visibility != ModVisibility.Public ||
                    op.WritePolicy != ModWritePolicy.ScopeAuthorityOnly) throw Bad();
            }
            else if (op.Scope == ModStateScope.Item && op.EntityUInt == 0) throw Bad();
        }
        private static void PutItems(NetDataWriter w, Item[] a, bool updating, HashSet<uint> ids, bool identity)
        {
            w.Put((byte)a.Length);
            foreach (var i in a)
            {
                if (i == null || i.Id == 0 || !ids.Add(i.Id) || updating != (i.Amount.HasValue || i.Health.HasValue) ||
                    i.Amount.HasValue && (!Finite(i.Amount.Value) || i.Amount.Value < 0f) ||
                    i.Health.HasValue && (!Finite(i.Health.Value) || i.Health.Value < 0f)) throw Bad();
                w.Put(i.Id); w.Put(identity ? 0u : i.Revision);
                if (!updating) continue;
                w.Put((byte)((i.Amount.HasValue ? 1 : 0) | (i.Health.HasValue ? 2 : 0)));
                if (i.Amount.HasValue) w.Put(i.Amount.Value);
                if (i.Health.HasValue) w.Put(i.Health.Value);
            }
        }
        internal static bool TryRead(byte[] data, out Request value)
        {
            value = null;
            if (data == null || data.Length < 34 || data.Length > MaxBytes) return false;
            try
            {
                var r = new NetDataReader(data);
                if (r.GetByte() != Version) return false;
                int kind = r.GetByte(); if (kind > 1) return false;
                var q = new Request { StatusOnly = kind == 1, Id = BubbleWire.ReadGuid(r), Attempt = BubbleWire.ReadGuid(r) };
                if (!q.StatusOnly)
                {
                    q.BubbleEpoch = r.GetUInt(); int region = r.GetByte();
                    q.ChargeRegion = region == None ? -1 : region; q.ChargeAmount = r.GetInt();
                    q.Consumed = GetItems(r, false); q.Updated = GetItems(r, true);
                    q.Created = new Spawn[Count(r)];
                    for (int n = 0; n < q.Created.Length; ++n)
                    {
                        var s = new Spawn { PrefabIndex = r.GetInt() };
                        byte boat = r.GetByte(); if (boat > 1) return false;
                        if (boat != 0) s.BoatIndex = r.GetUShort();
                        s.Pos = new Vector3(r.GetFloat(), r.GetFloat(), r.GetFloat());
                        s.Rot = new Quaternion(r.GetFloat(), r.GetFloat(), r.GetFloat(), r.GetFloat()); s.Amount = r.GetFloat();
                        q.Created[n] = s;
                    }
                    q.States = new State[Count(r)];
                    for (int n = 0; n < q.States.Length; ++n)
                    {
                        byte index = r.GetByte();
                        q.States[n] = new State { CreatedIndex = index == None ? (byte?)null : index, Write = ModStateWriteOp.Read(r) };
                    }
                }
                if (!r.EndOfData || !Equal(data, Encode(q))) return false;
                value = q; return true;
            }
            catch (Exception ex) when (IsReadError(ex)) { return false; }
        }
        private static bool IsReadError(Exception ex) => ex is InvalidDataException || ex is IOException || ex is ArgumentException ||
            ex is IndexOutOfRangeException || ex is OverflowException;
        private static int Count(NetDataReader r) { int n = r.GetByte(); if (n > Limit) throw Bad(); return n; }
        private static Item[] GetItems(NetDataReader r, bool update)
        {
            var items = new Item[Count(r)];
            for (int n = 0; n < items.Length; ++n)
            {
                var i = new Item { Id = r.GetUInt(), Revision = r.GetUInt() };
                if (update)
                {
                    byte mask = r.GetByte(); if (mask == 0 || mask > 3) throw Bad();
                    if ((mask & 1) != 0) i.Amount = r.GetFloat();
                    if ((mask & 2) != 0) i.Health = r.GetFloat();
                }
                items[n] = i;
            }
            return items;
        }
        private static bool Equal(byte[] a, byte[] b)
        {
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; ++i) if (a[i] != b[i]) return false;
            return true;
        }
        internal static byte[] Encode(Reply reply)
        {
            if (reply == null || reply.Id == Guid.Empty || (byte)reply.Status > (byte)OperationReceiptStatus.Pending ||
                reply.Intent == null || reply.Intent.Length != (reply.Durable ? 32 : 0) ||
                reply.Durable && reply.Status != OperationReceiptStatus.Applied && reply.Status != OperationReceiptStatus.DuplicateCached &&
                    reply.Status != OperationReceiptStatus.Rejected && reply.Status != OperationReceiptStatus.Conflict ||
                !reply.Durable && (reply.Status == OperationReceiptStatus.Applied || reply.Status == OperationReceiptStatus.DuplicateCached) ||
                reply.Created == null || reply.Created.Length > Limit || reply.Error == null || reply.Error.Length > 120 ||
                reply.Created.Length > 0 && reply.Status != OperationReceiptStatus.Applied && reply.Status != OperationReceiptStatus.DuplicateCached) throw Bad();
            var w = new NetDataWriter(); w.Put(Version); BubbleWire.PutGuid(w, reply.Id); BubbleWire.PutGuid(w, reply.Attempt);
            w.Put((byte)reply.Status); w.Put((byte)(reply.Durable ? 1 : 0));
            if (reply.Durable) w.Put(reply.Intent);
            w.Put((byte)reply.Created.Length);
            var seen = new HashSet<uint>();
            foreach (uint id in reply.Created) { if (id == 0 || !seen.Add(id)) throw Bad(); w.Put(id); }
            BubbleWire.PutBoundedString(w, reply.Error, 120); return w.CopyData();
        }
        internal static bool TryRead(byte[] data, out Reply value)
        {
            value = null;
            if (data == null || data.Length < 38 || data.Length > 600) return false;
            try
            {
                var r = new NetDataReader(data);
                if (r.GetByte() != Version) return false;
                var reply = new Reply { Id = BubbleWire.ReadGuid(r), Attempt = BubbleWire.ReadGuid(r), Status = (OperationReceiptStatus)r.GetByte() };
                byte durable = r.GetByte(); if (durable > 1) return false;
                reply.Durable = durable != 0;
                if (reply.Durable) { reply.Intent = new byte[32]; r.GetBytes(reply.Intent, 32); }
                reply.Created = new uint[Count(r)];
                for (int i = 0; i < reply.Created.Length; ++i) reply.Created[i] = r.GetUInt();
                reply.Error = BubbleWire.ReadBoundedString(r, 120);
                if (!r.EndOfData || !Equal(data, Encode(reply))) return false;
                value = reply; return true;
            }
            catch (Exception ex) when (IsReadError(ex)) { return false; }
        }
    }
}
