using System;
using System.Globalization;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;

namespace SailwindCoop.Net
{
    // One opt-in product definition, shared by Classic, Dedicated and the reflection bridge.
    // These are mod-scoped messages, not new global protocol IDs.
    internal static class ModConsumable
    {
        public const string ModGuid = "com.pander33.sailwind.signalflares";
        // Reviewed packages with the identical schema, four box/four unit IDs and economics.
        public const string PreviousBoxedVersion = "1.1.0", ModVersion = "1.1.1";
        internal const string SupportedVersions = "boxed schema " + "2";
        internal static bool IsBoxedVersion(string version) => !string.IsNullOrWhiteSpace(version);
        public const ushort Schema = 2, RequestId = 0xFB10, ResponseId = 0xFB11;
        public const uint ConfigFingerprint = 0x53460208u, PrefabFingerprint = 0x5FF05FF7u;
        public static readonly uint ModId = ModIdHasher.ComputeModId(ModGuid);
        public const int FirstBox = 24560, FirstUnit = 24564, Capacity = 8, Price = 80;
        public const int RestockMs = 120000;
        internal const int FirstWorldContentPrefab = FirstUnit + 4, MaxWorldContentCapacity = 64;
        // World Content only. A successful reply carries the zero-based belt slot in Remaining.
        internal const byte RecoverHeraldScroll = 4;
        internal const string HeraldContentGuid = "com.pander33.sailwind.heraldchat.content";
        internal const string HeraldScrollKey = "herald-scroll";
        public const uint NegotiatedFlag = 0x40u;
        internal const uint WorldContentNegotiatedFlag = 0x80u;
        internal const uint HeraldRecoveryFlag = 0x80000u;
        internal const uint WorldContentRegistrationFlag = 0x80u;
        internal static Vector3 MerchantAnchor(int port) =>
            port == 0 ? new Vector3(-43645.439f, 2.797f, -44054.786f) :
            port == 9 ? new Vector3(42932.872f, 4.093f, -41931.315f) :
            port == 15 ? new Vector3(5718.776f, 2.963f, 38995.014f) : Vector3.zero;
        public static bool IsPrefab(int index) => index >= FirstBox && index < FirstUnit + 4;
        public static bool IsCompatible(ModRegistrationRecord row) =>
            row != null && row.ModId == ModId && string.Equals(row.ModGuid, ModGuid, StringComparison.OrdinalIgnoreCase) &&
            row.Requirement == ModRequirementPolicy.WorldCritical && row.SchemaVersion == Schema &&
            row.ConfigFingerprint == ConfigFingerprint && row.PrefabFingerprint == PrefabFingerprint;

        internal sealed class Request
        {
            public Guid Id;
            public byte Op;
            public uint SourceId;
            public int PrefabIndex, ExpectedAmount;
            public string OfferKey = "";
        }

        internal sealed class Reply
        {
            public Guid Id;
            public bool Success;
            public uint GrantedId;
            public int Remaining;
            public string Reason = "";
        }

        public static bool TryValidate(Request request, out int portId, out int currency)
        {
            portId = currency = -1;
            if (request == null || request.Id == Guid.Empty || !IsPrefab(request.PrefabIndex)) return false;
            if (request.Op == 1)
            {
                if (request.SourceId != 0 || request.PrefabIndex >= FirstUnit || request.ExpectedAmount != Capacity ||
                    string.IsNullOrEmpty(request.OfferKey) || request.OfferKey.Length > 96) return false;
                string[] parts = request.OfferKey.Split(':');
                if (parts.Length != 2 && !(parts.Length == 5 && TryGetShelfPosition(request, out _))) return false;
                if (parts[1] != (request.PrefabIndex - FirstBox).ToString(CultureInfo.InvariantCulture)) return false;
                switch (parts[0])
                {
                    case "0": portId = 0; currency = 0; return true;
                    case "9": portId = 9; currency = 1; return true;
                    case "15": portId = 15; currency = 2; return true;
                    default: return false;
                }
            }
            if (request.SourceId == 0 || request.SourceId > int.MaxValue || !string.IsNullOrEmpty(request.OfferKey)) return false;
            return request.Op == 2 ? request.PrefabIndex < FirstUnit && request.ExpectedAmount > 0 && request.ExpectedAmount <= Capacity :
                   request.Op == 3 && request.PrefabIndex >= FirstUnit && request.ExpectedAmount == 1;
        }

        public static bool TryGetShelfPosition(Request request, out Vector3 realPos)
        {
            realPos = default;
            if (request == null || request.Op != 1 || string.IsNullOrEmpty(request.OfferKey) || request.OfferKey.Length > 96) return false;
            var parts = request.OfferKey.Split(':');
            if (parts.Length != 5 || !TryNumber(parts[2], out var x) ||
                !TryNumber(parts[3], out var y) || !TryNumber(parts[4], out var z)) return false;
            realPos = new Vector3(x, y, z);
            return true;
        }

        private static bool TryNumber(string text, out float value) =>
            float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) &&
            !float.IsNaN(value) && !float.IsInfinity(value);

        public static byte[] Encode(Request request)
        {
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream))
            {
                writer.Write(request.Id.ToByteArray());
                writer.Write(request.Op);
                writer.Write(request.SourceId);
                writer.Write(request.PrefabIndex);
                writer.Write(request.ExpectedAmount);
                writer.Write(request.OfferKey ?? "");
                return stream.ToArray();
            }
        }

        public static byte[] Encode(Reply reply)
        {
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream))
            {
                writer.Write(reply.Id.ToByteArray());
                writer.Write(reply.Success);
                writer.Write(reply.GrantedId);
                writer.Write(reply.Remaining);
                string reason = reply.Reason ?? "";
                writer.Write(reason.Length > 120 ? reason.Substring(0, 120) : reason);
                return stream.ToArray();
            }
        }

        public static bool TryRead(byte[] data, out Request request) => ReadRequest(data, false, out request);

        internal static bool TryReadWorldContent(byte[] data, out Request request) => ReadRequest(data, true, out request);

        internal static uint WorldContentPrefabFingerprint(IEnumerable<string> productRows) => WorldContentFingerprint(productRows);

        internal static uint WorldContentFingerprint(IEnumerable<string> rows)
        {
            var sorted = new List<string>(rows);
            sorted.Sort(StringComparer.Ordinal);
            uint crc = Crc32.Compute(Encoding.UTF8.GetBytes(string.Join("\n", sorted) + "\n"));
            return crc == 0 ? 1u : crc;
        }

        internal static bool IsWorldContentKey(string key)
        {
            if (string.IsNullOrEmpty(key) || key.Length > 48) return false;
            foreach (char c in key)
                if (c != '-' && c != '_' && (c < 'a' || c > 'z') && (c < '0' || c > '9')) return false;
            return true;
        }

        internal static bool ValidWorldContentRequest(Request value)
        {
            if (value == null || value.Id == Guid.Empty || value.PrefabIndex < FirstWorldContentPrefab || value.PrefabIndex > short.MaxValue ||
                value.ExpectedAmount <= 0 || value.ExpectedAmount > MaxWorldContentCapacity) return false;
            if (value.Op == 1) return value.SourceId == 0 && IsWorldContentKey(value.OfferKey);
            if (value.Op == RecoverHeraldScroll)
                return value.SourceId == 0 && value.ExpectedAmount == 1 && string.IsNullOrEmpty(value.OfferKey);
            return value.SourceId > 0 && value.SourceId <= int.MaxValue && string.IsNullOrEmpty(value.OfferKey) &&
                (value.Op == 2 || (value.Op == 3 && value.ExpectedAmount == 1));
        }

        private static bool ReadRequest(byte[] data, bool worldContent, out Request request)
        {
            request = null;
            if (data == null || data.Length < 30 || data.Length > 128) return false;
            try
            {
                using (var reader = new BinaryReader(new MemoryStream(data, false), Encoding.UTF8))
                {
                    var value = new Request { Id = new Guid(reader.ReadBytes(16)), Op = reader.ReadByte(),
                        SourceId = reader.ReadUInt32(), PrefabIndex = reader.ReadInt32(), ExpectedAmount = reader.ReadInt32(),
                        OfferKey = reader.ReadString() };
                    if (reader.BaseStream.Position != data.Length ||
                        !(worldContent ? ValidWorldContentRequest(value) : TryValidate(value, out _, out _))) return false;
                    request = value;
                    return true;
                }
            }
            catch (Exception ex) when (ex is IOException || ex is ArgumentException || ex is FormatException) { return false; }
        }

        public static bool TryRead(byte[] data, out Reply reply) => ReadReply(data, Capacity, out reply);

        internal static bool TryReadWorldContent(byte[] data, out Reply reply) => ReadReply(data, MaxWorldContentCapacity, out reply);

        private static bool ReadReply(byte[] data, int maxCapacity, out Reply reply)
        {
            reply = null;
            if (data == null || data.Length < 26 || data.Length > 400) return false;
            try
            {
                using (var reader = new BinaryReader(new MemoryStream(data, false), Encoding.UTF8))
                {
                    var value = new Reply { Id = new Guid(reader.ReadBytes(16)), Success = reader.ReadBoolean(),
                        GrantedId = reader.ReadUInt32(), Remaining = reader.ReadInt32(), Reason = reader.ReadString() };
                    if (reader.BaseStream.Position != data.Length || value.Id == Guid.Empty || value.Reason.Length > 120 ||
                        value.Remaining < 0 || value.Remaining > maxCapacity || value.GrantedId > int.MaxValue) return false;
                    reply = value;
                    return true;
                }
            }
            catch (Exception ex) when (ex is IOException || ex is ArgumentException || ex is FormatException) { return false; }
        }
    }
}
