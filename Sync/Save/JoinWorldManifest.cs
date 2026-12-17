using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace SailwindCoop.Sync
{
    /// <summary>The host's actual item slots and required boat bundles for this save transfer.</summary>
    internal sealed class JoinWorldManifest
    {
        internal const int MaxBytes = 60000;
        internal const int PrefabHashBytes = 16;
        internal const int BundleHashBytes = 32;
        private const int MaxNameChars = 48;
        private const int MaxNameBytes = MaxNameChars * 4;
        private const int MaxPrefabs = MaxBytes / (sizeof(int) + PrefabHashBytes + 1);
        private const int MaxBoats = 3;
        internal const int MaxTerraBytes = 16384;
        private static readonly UTF8Encoding TextEncoding = new UTF8Encoding(false, true);

        internal readonly Dictionary<int, PrefabIdentity> Prefabs = new Dictionary<int, PrefabIdentity>();
        internal readonly Dictionary<int, BoatRequirement> Boats = new Dictionary<int, BoatRequirement>();
        internal byte[] TerraWorld = Array.Empty<byte>();

        internal readonly struct PrefabIdentity
        {
            internal readonly string Name;
            internal readonly byte[] Hash;

            internal PrefabIdentity(string name, byte[] hash)
            {
                Name = name;
                Hash = hash;
            }
        }

        internal readonly struct BoatRequirement
        {
            internal readonly string Version;
            internal readonly byte[] Hash;

            internal BoatRequirement(string version, byte[] hash)
            {
                Version = version;
                Hash = hash;
            }
        }

        internal byte[] Encode()
        {
            if (Prefabs.Count == 0 || Prefabs.Count > MaxPrefabs || Boats.Count > MaxBoats)
                throw new InvalidDataException("the world has an unsupported number of registered items or boat packages");
            if (TerraWorld.Length > MaxTerraBytes)
                throw new InvalidDataException("the Terra Incognita world descriptor is too large");

            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream, TextEncoding))
            {
                writer.Write((byte)Boats.Count);
                foreach (var boat in Boats)
                {
                    writer.Write((ushort)boat.Key);
                    WriteName(writer, boat.Value.Version);
                    writer.Write(boat.Value.Hash);
                }

                writer.Write((ushort)Prefabs.Count);
                foreach (var prefab in Prefabs)
                {
                    writer.Write(prefab.Key);
                    writer.Write(prefab.Value.Hash);
                    WriteName(writer, prefab.Value.Name);
                }
                writer.Write((ushort)TerraWorld.Length);
                writer.Write(TerraWorld);

                if (stream.Length > MaxBytes)
                    throw new InvalidDataException("the registered item list is too large to send while joining");
                return stream.ToArray();
            }
        }

        internal static JoinWorldManifest Decode(byte[] data)
        {
            if (data == null || data.Length == 0 || data.Length > MaxBytes)
                throw new InvalidDataException("the world compatibility list is missing or too large");

            using (var stream = new MemoryStream(data, writable: false))
            using (var reader = new BinaryReader(stream, TextEncoding))
            {
                var result = new JoinWorldManifest();
                int boats = reader.ReadByte();
                if (boats > MaxBoats) throw new InvalidDataException("too many required boat packages");
                for (int i = 0; i < boats; i++)
                {
                    int sceneIndex = reader.ReadUInt16();
                    string version = ReadName(reader);
                    var hash = ReadHash(reader, BundleHashBytes);
                    if (sceneIndex == 0 || version.Length == 0 || result.Boats.ContainsKey(sceneIndex))
                        throw new InvalidDataException("invalid required boat package");
                    result.Boats.Add(sceneIndex, new BoatRequirement(version, hash));
                }

                int prefabs = reader.ReadUInt16();
                if (prefabs == 0 || prefabs > MaxPrefabs ||
                    prefabs * (sizeof(int) + PrefabHashBytes + 1) > stream.Length - stream.Position)
                    throw new InvalidDataException("invalid registered item count");
                for (int i = 0; i < prefabs; i++)
                {
                    int index = reader.ReadInt32();
                    var hash = ReadHash(reader, PrefabHashBytes);
                    string name = ReadName(reader);
                    if (index < 0 || result.Prefabs.ContainsKey(index))
                        throw new InvalidDataException("invalid or duplicate item index");
                    result.Prefabs.Add(index, new PrefabIdentity(name, hash));
                }

                int terraLength = reader.ReadUInt16();
                if (terraLength > MaxTerraBytes || terraLength != stream.Length - stream.Position)
                    throw new InvalidDataException("invalid Terra Incognita world descriptor length");
                result.TerraWorld = terraLength == 0 ? Array.Empty<byte>() : ReadHash(reader, terraLength);
                return result;
            }
        }

        internal string CatalogProblem(int localLength, Func<int, PrefabIdentity?> identifyLocal, Func<int, string> localSlotName,
            bool requireExactCatalog, Func<int, PrefabIdentity, PrefabIdentity, bool> matchesKnownAlias = null)
        {
            foreach (var prefab in Prefabs)
            {
                if (prefab.Key < 0 || prefab.Key >= localLength)
                {
                    if (requireExactCatalog) return ItemProblem(prefab.Key, null);
                    continue;
                }
                var local = identifyLocal(prefab.Key);
                if (!local.HasValue)
                {
                    if (requireExactCatalog) return ItemProblem(prefab.Key, null);
                    continue;
                }
                string problem = ItemProblem(prefab.Key, local.Value, matchesKnownAlias);
                if (problem != null) return problem;
            }
            if (requireExactCatalog)
            {
                for (int i = 0; i < localLength; i++)
                {
                    string name = localSlotName(i);
                    if (name != null && !Prefabs.ContainsKey(i))
                        return "item slot " + i + " is '" + name + "' here and is missing on the host";
                }
            }
            return null;
        }

        internal string ItemProblem(int index, PrefabIdentity? local,
            Func<int, PrefabIdentity, PrefabIdentity, bool> matchesKnownAlias = null)
        {
            if (!Prefabs.TryGetValue(index, out var host))
                return "the host's save uses item slot " + index + ", which is missing on the host";
            if (!local.HasValue)
                return "item slot " + index + " is '" + host.Name + "' on the host and is missing here";
            var guest = local.Value;
            if (!ModCatalog.Equal(host.Hash, guest.Hash) && matchesKnownAlias?.Invoke(index, host, guest) != true)
                return "item slot " + index + " differs: host '" + host.Name + "' (" + ShortHash(host.Hash) +
                    "), local '" + guest.Name + "' (" + ShortHash(guest.Hash) + ")";
            return null;
        }

        private static string ShortHash(byte[] hash) => BitConverter.ToString(hash, 0, 4).Replace("-", "");

        private static void WriteName(BinaryWriter writer, string value)
        {
            value = value ?? "";
            if (value.Length > MaxNameChars)
            {
                int count = MaxNameChars;
                if (char.IsHighSurrogate(value[count - 1])) count--;
                value = value.Substring(0, count);
            }
            byte[] bytes = TextEncoding.GetBytes(value);
            writer.Write((byte)bytes.Length);
            writer.Write(bytes);
        }

        private static string ReadName(BinaryReader reader)
        {
            int length = reader.ReadByte();
            if (length > MaxNameBytes) throw new InvalidDataException("world compatibility name is too long");
            return TextEncoding.GetString(ReadHash(reader, length));
        }

        private static byte[] ReadHash(BinaryReader reader, int length)
        {
            var bytes = reader.ReadBytes(length);
            if (bytes.Length != length) throw new InvalidDataException("truncated world compatibility list");
            return bytes;
        }
    }
}
