using System;
using System.Collections.Generic;
using System.IO;
using LiteNetLib.Utils;

namespace SailwindCoop.Net
{
    // Server-owned presentation of canonical persisted age. Carry no fees and
    // accept no client updates. The stamp is the physical item revision at the start of this stay (or exit).
    public sealed class CargoStorageAgeMsg : INetMessage
    {
        internal const int Limit = 48;
        public struct Row
        {
            public int ItemId, PrefabIndex, Carrier, Days;
            public uint Revision;
            internal bool Valid => ItemId > 0 && PrefabIndex > 0 && Carrier >= -1 &&
                Days >= 0 && (Carrier >= 0 || Days == 0) && Revision > 0;
        }

        public Row[] Rows = Array.Empty<Row>();
        public MsgType Type => MsgType.CargoStorageAge;

        public void Serialize(NetDataWriter w)
        {
            if (Rows == null || Rows.Length > Limit) throw new InvalidDataException("Invalid cargo age count.");
            w.Put((byte)Rows.Length);
            foreach (var row in Rows)
            {
                if (!row.Valid) throw new InvalidDataException("Invalid cargo storage age.");
                w.Put(row.ItemId); w.Put(row.PrefabIndex); w.Put(row.Carrier); w.Put(row.Days); w.Put(row.Revision);
            }
        }

        public void Deserialize(NetDataReader r)
        {
            int count = r.GetByte();
            if (count > Limit || r.AvailableBytes != count * 20) throw new InvalidDataException("Invalid cargo age count.");
            Rows = new Row[count];
            for (int i = 0; i < count; i++)
            {
                var row = new Row { ItemId = r.GetInt(), PrefabIndex = r.GetInt(), Carrier = r.GetInt(),
                    Days = r.GetInt(), Revision = r.GetUInt() };
                if (!row.Valid) throw new InvalidDataException("Invalid cargo storage age.");
                Rows[i] = row;
            }
        }
    }

    // Cached age may precede the matching item state (or the other way
    // around). Associate it with a carrier stay, never a later pose of that stay.
    internal sealed class CargoStorageAgeReplica
    {
        private CargoStorageAgeMsg.Row _age;
        private int _carrier = -2; // no authoritative membership observed
        private uint _confirmedFloor, _blockedThrough;
        private bool _hasAge;

        internal void ConfirmMembership(int carrier, uint revision)
        {
            if (revision < _confirmedFloor || _carrier == carrier) return;
            // A first projection could be a snapshot of a long existing stay:
            // its age stamp can legitimately predate the current snapshot pose.
            if (_carrier != -2) _confirmedFloor = revision;
            _carrier = carrier;
        }

        internal void InvalidateLocalMove(uint lastKnownRevision)
        {
            _blockedThrough = Math.Max(_blockedThrough, Math.Max(lastKnownRevision,
                _hasAge ? _age.Revision : _confirmedFloor));
        }

        internal bool Receive(CargoStorageAgeMsg.Row row)
        {
            if (!row.Valid || row.Revision <= _blockedThrough || row.Revision < _confirmedFloor ||
                (_hasAge && (row.Revision < _age.Revision || (row.Revision == _age.Revision &&
                 row.Carrier == _age.Carrier && row.Days < _age.Days)))) return false;
            _age = row;
            _hasAge = true;
            return true;
        }

        internal uint AgeRevision => _hasAge ? _age.Revision : 0;

        internal bool TryGetDays(int prefab, int carrier, out int days, uint generationFloor = 0)
        {
            days = 0;
            if (!_hasAge || _age.PrefabIndex != prefab || _age.Carrier != carrier ||
                _age.Revision <= _blockedThrough || _age.Revision < _confirmedFloor ||
                generationFloor == uint.MaxValue || _age.Revision < generationFloor) return false;
            days = _age.Days;
            return true;
        }
    }

    // Only tracked or pending age replicas consume the budget. Retirement
    // fencing belongs to the existing authoritative item lifecycle ledger.
    internal sealed class CargoStorageAgeCache
    {
        private readonly Dictionary<int, CargoStorageAgeReplica> _rows = new Dictionary<int, CargoStorageAgeReplica>();
        private readonly int _limit;

        internal CargoStorageAgeCache(int limit = 32768) => _limit = limit;

        internal bool TryGet(int id, out CargoStorageAgeReplica replica) => _rows.TryGetValue(id, out replica);

        internal bool TryTrack(int id, out CargoStorageAgeReplica replica)
        {
            if (_rows.TryGetValue(id, out replica)) return true;
            if (id <= 0 || _rows.Count >= _limit) return false;
            _rows[id] = replica = new CargoStorageAgeReplica();
            return true;
        }

        internal bool Receive(CargoStorageAgeMsg.Row row, bool retired, uint floor)
        {
            if (retired) { Forget(row.ItemId); return false; }
            if (!row.Valid || floor == uint.MaxValue || row.Revision < floor ||
                !_rows.TryGetValue(row.ItemId, out var replica) &&
                    (row.Carrier < 0 || !TryTrack(row.ItemId, out replica))) return false;
            return replica.Receive(row);
        }

        internal uint Forget(int id)
        {
            if (!_rows.TryGetValue(id, out var replica)) return 0;
            _rows.Remove(id);
            return replica.AgeRevision;
        }

        internal void Clear() => _rows.Clear();
    }
}
