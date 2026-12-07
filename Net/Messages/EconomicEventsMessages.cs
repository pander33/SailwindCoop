using System;
using System.Collections.Generic;
using System.IO;
using LiteNetLib.Utils;

namespace SailwindCoop.Net
{
    public struct EconomicEventEntry : IEquatable<EconomicEventEntry>
    {
        public int Port, Event, StartDay, EndDay;

        public bool Equals(EconomicEventEntry other) => Port == other.Port && Event == other.Event &&
            StartDay == other.StartDay && EndDay == other.EndDay;
    }

    public sealed class EconomicEventsStateMsg : INetMessage
    {
        public uint Revision, BaseRevision;
        public bool Full;
        public EconomicEventEntry[] Entries = Array.Empty<EconomicEventEntry>();
        public MsgType Type => MsgType.EconomicEventsState;

        public void Serialize(NetDataWriter writer)
        {
            if (Entries.Length > ushort.MaxValue) throw new InvalidDataException("too many event ports");
            writer.Put(Revision);
            writer.Put(BaseRevision);
            writer.Put(Full);
            writer.Put((ushort)Entries.Length);
            foreach (var entry in Entries)
            {
                writer.Put(entry.Port);
                writer.Put(entry.Event);
                writer.Put(entry.StartDay);
                writer.Put(entry.EndDay);
            }
        }

        public void Deserialize(NetDataReader reader)
        {
            Revision = reader.GetUInt();
            BaseRevision = reader.GetUInt();
            Full = reader.GetBool();
            int count = reader.GetUShort();
            if (count > reader.AvailableBytes / 16) throw new InvalidDataException("truncated event ports");
            Entries = new EconomicEventEntry[count];
            var ports = new HashSet<int>();
            for (int i = 0; i < count; i++)
            {
                var entry = new EconomicEventEntry
                {
                    Port = reader.GetInt(), Event = reader.GetInt(),
                    StartDay = reader.GetInt(), EndDay = reader.GetInt(),
                };
                if (!ports.Add(entry.Port)) throw new InvalidDataException("duplicate event port");
                Entries[i] = entry;
            }
        }
    }
}
