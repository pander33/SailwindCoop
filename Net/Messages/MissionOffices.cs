using System;
using System.Collections.Generic;
using System.IO;
using LiteNetLib.Utils;

namespace SailwindCoop.Net
{
    /// <summary>
    /// The goods a port's mission office (<c>IslandMissionOffice</c>) holds for delivery contracts. The office
    /// takes them from the port's stock, so both travel together in <see cref="EconomyStateMsg"/>.
    /// </summary>
    public struct MissionOffice
    {
        internal const byte Marker = 0xEA;
        public const int MaxPlaces = 1024;

        public short Port;
        /// <summary>The place the office exchanges next.</summary>
        public int Slot;
        /// <summary>Good index per place; 0 = empty.</summary>
        public int[] Goods;

        internal bool Valid
        {
            get
            {
                if (Port < 0 || Goods == null || Goods.Length == 0 || Goods.Length > MaxPlaces || Slot < 0 || Slot >= Goods.Length) return false;
                foreach (int good in Goods) if (good < 0 || good >= EconomyStateMsg.MaxGoods) return false;
                return true;
            }
        }

        internal MissionOffice Clone() => new MissionOffice { Port = Port, Slot = Slot, Goods = (int[])Goods.Clone() };

        internal bool Same(MissionOffice other)
        {
            if (Slot != other.Slot || Goods.Length != other.Goods.Length) return false;
            for (int i = 0; i < Goods.Length; i++) if (Goods[i] != other.Goods[i]) return false;
            return true;
        }

        /// <summary>Empties up to <paramref name="count"/> places, in the order of the game's own office.</summary>
        internal static int Take(int[] goods, int good, int count)
        {
            int taken = 0;
            for (int i = 0; i < goods.Length && taken < count; i++)
                if (goods[i] == good) { goods[i] = 0; taken++; }
            return taken;
        }

        /// <summary>Fills the empty places as a running game has them. The game keeps the first half for goods
        /// that need no reputation. Returns whether anything changed.</summary>
        internal static bool FillEmpty(int[] goods, IList<int> open, IList<int> all, Func<int, int> random)
        {
            bool changed = false;
            for (int i = 0; i < goods.Length; i++)
            {
                if (goods[i] != 0) continue;
                var pool = i < goods.Length / 2f ? open : all;
                if (pool.Count == 0) continue;
                goods[i] = pool[random(pool.Count)];
                changed = true;
            }
            return changed;
        }

        internal static void Write(NetDataWriter w, MissionOffice[] offices)
        {
            if (offices.Length > EconomyStateMsg.MaxPorts) throw new InvalidDataException("mission office count " + offices.Length);
            w.Put((ushort)offices.Length);
            foreach (var office in offices)
            {
                if (!office.Valid) throw new InvalidDataException("invalid mission office " + office.Port);
                w.Put(office.Port);
                w.Put((ushort)office.Slot);
                w.Put((ushort)office.Goods.Length);
                foreach (int good in office.Goods) w.Put((ushort)good);
            }
        }

        internal static MissionOffice[] Read(NetDataReader r)
        {
            int count = r.GetUShort();
            if (count > EconomyStateMsg.MaxPorts || count * 6 > r.AvailableBytes)
                throw new InvalidDataException("mission office count " + count);
            var offices = new MissionOffice[count];
            for (int i = 0; i < count; i++)
            {
                var office = new MissionOffice { Port = r.GetShort(), Slot = r.GetUShort() };
                int places = r.GetUShort();
                if (places > MaxPlaces || places * 2 > r.AvailableBytes) throw new InvalidDataException("mission office size " + places);
                office.Goods = new int[places];
                for (int g = 0; g < places; g++) office.Goods[g] = r.GetUShort();
                offices[i] = office;
            }
            return offices;
        }
    }

    /// <summary>Goods that an accepted contract took from a port's mission office.</summary>
    public struct MissionOfficeTake
    {
        internal const int MaxTakes = 64;
        public short Port, Good, Count;
    }
}
