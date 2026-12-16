using System;
using System.Collections.Generic;
using System.IO;
using LiteNetLib.Utils;

namespace SailwindCoop.Net
{
    // Exact EO 1.2.4 continuation for the elected native simulation. The
    // normal market fields are still the public, version-independent view.
    internal sealed class EoMarketContinuation
    {
        internal const byte Marker = 0xEE;
        internal const int MaxHistory = 4096;
        internal int NextEventId;
        // A negative discriminator cannot collide with a legacy event counter.
        // Old snapshots remain readable, but cannot nominate a new simulator
        // without evidence of the original EO configuration.
        internal string SettingsSha256 = "";
        internal static bool ValidSettings(string hash)
        {
            if (hash == null || hash.Length != 64) return false;
            foreach (char c in hash)
                if (!(c >= '0' && c <= '9') && !(c >= 'a' && c <= 'f')) return false;
            return true;
        }
        internal int[] PickedGoods = Array.Empty<int>(), PickedPorts = Array.Empty<int>(), Heard = Array.Empty<int>();
        internal double[] NpcPressure = new double[4];
        internal Clock[] Clocks = Array.Empty<Clock>();

        internal struct Clock
        {
            internal short Port;
            internal double Production, Warehouse;
            internal int Slot, Pending;
            internal bool Blocked;
        }

        internal bool IsValid(EconomyStateMsg message)
        {
            if (message == null || message.VanillaStock || !message.HasFx || !message.HasDemand ||
                message.AckSeq != 0 || message.FxDay < 0 || NextEventId < 0 ||
                !ValidHistory(PickedGoods, EconomyStateMsg.MaxGoods - 1) ||
                !ValidHistory(PickedPorts, short.MaxValue) || !ValidHistory(Heard, NextEventId) ||
                NpcPressure?.Length != 4 || Clocks == null || Clocks.Length > EconomyStateMsg.MaxPorts)
                return false;
            foreach (var value in NpcPressure) if (!Finite(value)) return false;
            var clocks = new HashSet<short>();
            foreach (var clock in Clocks)
                if (clock.Port < 0 || !clocks.Add(clock.Port) || !Finite(clock.Production) ||
                    !Finite(clock.Warehouse) || clock.Slot < 0 || clock.Pending < 0)
                    return false;
            if (message.Events == null) return false;
            var ids = new HashSet<int>();
            foreach (var entry in message.Events)
                if (entry.Id <= 0 || entry.Id > NextEventId || !ids.Add(entry.Id)) return false;
            return true;
        }

        private static bool ValidHistory(int[] values, int limit)
        {
            if (values == null || values.Length > MaxHistory) return false;
            foreach (int value in values) if (value < 0 || value > limit) return false;
            return true;
        }

        private static bool Finite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);

        internal void Write(NetDataWriter writer)
        {
            if (!string.IsNullOrEmpty(SettingsSha256))
            {
                if (!ValidSettings(SettingsSha256)) throw new InvalidDataException("Invalid native market settings.");
                writer.Put(-1);
                writer.Put(System.Text.Encoding.ASCII.GetBytes(SettingsSha256));
            }
            writer.Put(NextEventId);
            WriteList(writer, PickedGoods);
            WriteList(writer, PickedPorts);
            WriteList(writer, Heard);
            foreach (double value in NpcPressure) writer.Put(value);
            writer.Put((ushort)Clocks.Length);
            foreach (Clock row in Clocks)
            {
                writer.Put(row.Port); writer.Put(row.Production); writer.Put(row.Warehouse);
                writer.Put(row.Slot); writer.Put(row.Pending); writer.Put(row.Blocked);
            }
        }

        private static void WriteList(NetDataWriter writer, int[] rows)
        {
            writer.Put((ushort)rows.Length);
            foreach (int row in rows) writer.Put(row);
        }

        internal static EoMarketContinuation Read(NetDataReader reader)
        {
            var result = new EoMarketContinuation { NextEventId = reader.GetInt() };
            if (result.NextEventId == -1)
            {
                if (reader.AvailableBytes < 68) throw new InvalidDataException("Missing native market settings.");
                var digest = new byte[64];
                reader.GetBytes(digest, 64);
                result.SettingsSha256 = System.Text.Encoding.ASCII.GetString(digest);
                if (!ValidSettings(result.SettingsSha256)) throw new InvalidDataException("Invalid native market settings.");
                result.NextEventId = reader.GetInt();
            }
            result.PickedGoods = ReadList(reader); result.PickedPorts = ReadList(reader); result.Heard = ReadList(reader);
            for (int i = 0; i < result.NpcPressure.Length; i++) result.NpcPressure[i] = reader.GetDouble();
            int rows = reader.GetUShort();
            if (rows > EconomyStateMsg.MaxPorts || rows * 27 != reader.AvailableBytes)
                throw new InvalidDataException("Invalid EO market clock count.");
            result.Clocks = new Clock[rows];
            for (int i = 0; i < rows; i++)
                result.Clocks[i] = new Clock { Port = reader.GetShort(), Production = reader.GetDouble(),
                    Warehouse = reader.GetDouble(), Slot = reader.GetInt(), Pending = reader.GetInt(), Blocked = reader.GetBool() };
            return result;
        }

        private static int[] ReadList(NetDataReader reader)
        {
            int rows = reader.GetUShort();
            if (rows > MaxHistory || rows * sizeof(int) > reader.AvailableBytes)
                throw new InvalidDataException("Invalid EO market history count.");
            var list = new int[rows];
            for (int i = 0; i < rows; i++) list[i] = reader.GetInt();
            return list;
        }
    }
}
