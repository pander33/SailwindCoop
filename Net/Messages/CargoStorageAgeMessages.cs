using System;
using System.IO;
using LiteNetLib.Utils;

namespace SailwindCoop.Net
{
    // Server-owned presentation of canonical persisted age. Carry no fees and
    // accept no client updates. The revision is the physical item revision.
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
}
