using System;
using System.Collections.Generic;
using LiteNetLib.Utils;

namespace SailwindCoop.Net
{
    /// <summary>How the current world treats one mod. The server decides; the mod author only declares needs.</summary>
    public enum ModWorldStatus : byte
    {
        /// <summary>The mod runs; players without it can still join.</summary>
        Optional = 0,
        /// <summary>The server requires the mod from everyone.</summary>
        Required = 1,
        /// <summary>The mod must not change shared state in this world.</summary>
        Inactive = 2,
    }

    /// <summary>Payloads of the Mod API v5 subtypes carried by <see cref="BubbleControlEnvelopeMsg"/>.</summary>
    internal static class ModScopeWire
    {
        /// <summary>Bit of <see cref="ModRegistrationRecord.Flags"/>: the mod replaces its built-in adapter.</summary>
        internal const uint SelfSyncedRegistration = 0x200u;

        internal const int MaxStatusRows = 128;
        private const int MaxGuidChars = 256; // The capability inventory limit, not the shorter Mod API one.

        internal static BubbleControlEnvelopeMsg WriteStatusList(IReadOnlyList<KeyValuePair<string, ModWorldStatus>> rows)
        {
            int count = Math.Min(rows?.Count ?? 0, MaxStatusRows);
            var w = new NetDataWriter();
            w.Put((byte)count);
            for (int i = 0; i < count; i++)
            {
                w.Put(rows[i].Key ?? "");
                w.Put((byte)rows[i].Value);
            }
            return Envelope(ModBubbleControlSubType.ModWorldStatusList, w);
        }

        internal static bool TryReadStatusList(byte[] payload, out KeyValuePair<string, ModWorldStatus>[] rows)
        {
            rows = Array.Empty<KeyValuePair<string, ModWorldStatus>>();
            if (payload == null) return false;
            try
            {
                var r = new NetDataReader(payload);
                int count = r.GetByte();
                if (count > MaxStatusRows) return false;
                var list = new KeyValuePair<string, ModWorldStatus>[count];
                for (int i = 0; i < count; i++)
                {
                    string guid = r.GetString();
                    byte status = r.GetByte();
                    if (string.IsNullOrEmpty(guid) || guid.Length > MaxGuidChars || status > (byte)ModWorldStatus.Inactive)
                        return false;
                    list[i] = new KeyValuePair<string, ModWorldStatus>(guid, (ModWorldStatus)status);
                }
                if (!r.EndOfData) return false;
                rows = list;
                return true;
            }
            catch (Exception)
            {
                return false; // LiteNetLib reports a short buffer by throwing.
            }
        }

        private static BubbleControlEnvelopeMsg Envelope(ModBubbleControlSubType subType, NetDataWriter w) =>
            new BubbleControlEnvelopeMsg { SubType = (ushort)subType, Payload = w.CopyData() };
    }
}
