using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using BepInEx.Bootstrap;
using BepInEx.Configuration;
using HarmonyLib;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>Compares Terra Incognita's generation inputs and the generated island layout.</summary>
    internal static class TerraIncognitaCompat
    {
        internal const string Guid = "com.terraincognita";
        private const byte DescriptorVersion = 2;
        private const int HashSize = 32;
        private const int MaxDescriptorBytes = 16384;
        private const int MaxIslands = 128;
        private const int MaxIslandNameBytes = 64;
        private const float PositionTolerance = 1f;
        private const float YawTolerance = 0.5f;
        private const string IslandPrefix = "terra incognita ";
        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);
        private static ConfigFile _config;
        private static FieldInfo _seed, _spawned;
        private static System.Guid _assemblyId;
        private static bool _installed, _ready;
        private static World _loading;

        internal static void Install(Harmony harmony)
        {
            _installed = Chainloader.PluginInfos.TryGetValue(Guid, out var info);
            if (!_installed) return;
            if (info.Instance == null) throw new InvalidOperationException("Terra Incognita is not loaded");

            var assembly = info.Instance.GetType().Assembly;
            var pluginType = assembly.GetType("TerraIncognita.Plugin", throwOnError: true);
            var saveSeed = assembly.GetType("TerraIncognita.SaveSeed", throwOnError: true);
            _seed = AccessTools.DeclaredField(pluginType, "Seed");
            _spawned = AccessTools.DeclaredField(pluginType, "Spawned");
            var fromSave = AccessTools.DeclaredMethod(saveSeed, "FromSave", new[] { typeof(int) });
            if (_seed?.IsStatic != true || _seed.FieldType != typeof(int) ||
                _spawned?.IsStatic != true || _spawned.FieldType != typeof(bool) ||
                fromSave?.IsStatic != true || fromSave.ReturnType != typeof(int))
                throw new MissingMemberException("Terra Incognita 0.1.1 generation members");

            _config = info.Instance.Config;
            _assemblyId = assembly.ManifestModule.ModuleVersionId;
            harmony.Patch(fromSave, postfix: new HarmonyMethod(typeof(TerraIncognitaCompat), nameof(AfterReadSeed)));
            _ready = true;
        }

        private static void AfterReadSeed(int __0, ref int __result)
        {
            try
            {
                if (_loading != null && CoopBehaviour.Instance?.SaveTransfer?.LoadingHostCopyFor(__0) == true)
                    __result = _loading.Seed;
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[Terra Incognita] Could not set the host's world seed: " + e.Message); }
        }

        internal static byte[] CaptureHostWorld()
        {
            if (!_installed) return Array.Empty<byte>();
            if (!_ready || !(bool)_spawned.GetValue(null))
                throw new InvalidOperationException("the host's Terra Incognita world is unavailable for comparison");
            if (!TryCaptureLayout(out var layout))
                throw new InvalidOperationException("the host's Terra Incognita island layout is unavailable");
            if (layout.Count > MaxIslands)
                throw new InvalidOperationException("the host's Terra Incognita world has too many islands to verify");

            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream, StrictUtf8))
            {
                writer.Write(DescriptorVersion);
                writer.Write((int)_seed.GetValue(null));
                writer.Write(_assemblyId.ToByteArray());
                writer.Write(SettingsHash());
                writer.Write((ushort)layout.Count);
                foreach (var island in layout)
                {
                    WriteIslandName(writer, island.Name);
                    writer.Write(island.X);
                    writer.Write(island.Z);
                    writer.Write(island.Yaw);
                }
                if (stream.Length > MaxDescriptorBytes)
                    throw new InvalidOperationException("the host's Terra Incognita island layout is too large to send");
                return stream.ToArray();
            }
        }

        internal static string ValidateGuestWorld(byte[] data)
        {
            if (data == null || data.Length == 0)
                return _installed ? "Disable Terra Incognita to join this world's island layout" : null;
            if (!_ready)
                return _installed ? "This Terra Incognita build could not be verified" :
                    "Install the host's Terra Incognita build to join this world";

            var host = Read(data);
            if (host.AssemblyId != _assemblyId)
                return "Install the same Terra Incognita build as the host";
            if (!host.Settings.SequenceEqual(SettingsHash()))
                return "Match the host's Terra Incognita world settings before joining";

            // Terra Incognita only generates once per process. Matching inputs
            // are insufficient if another world was already generated locally.
            if (!(bool)_spawned.GetValue(null)) return null;
            if ((int)_seed.GetValue(null) != host.Seed || !TryCaptureLayout(out var layout) || !LayoutsMatch(host.Layout, layout))
                return "This game has already generated different Terra Incognita islands. Restart the game and join from the title screen";
            return null;
        }

        internal static void BeginGuestLoad(byte[] data) =>
            _loading = data == null || data.Length == 0 ? null : Read(data);

        internal static string ValidateLoadedWorld()
        {
            var host = _loading;
            if (host == null) return null;
            if (!(bool)_spawned.GetValue(null) || (int)_seed.GetValue(null) != host.Seed ||
                !TryCaptureLayout(out var layout) || !LayoutsMatch(host.Layout, layout))
                return "Terra Incognita generated a different island layout. Match the host's island mods and restart the game";
            return null;
        }

        internal static void EndGuestLoad() => _loading = null;

        private static World Read(byte[] data)
        {
            const int headerSize = sizeof(byte) + sizeof(int) + 16 + HashSize + sizeof(ushort);
            if (data == null || data.Length < headerSize || data.Length > MaxDescriptorBytes)
                throw new InvalidDataException("Invalid Terra Incognita world descriptor");
            using (var stream = new MemoryStream(data, writable: false))
            using (var reader = new BinaryReader(stream, StrictUtf8))
            {
                if (reader.ReadByte() != DescriptorVersion)
                    throw new InvalidDataException("Unknown Terra Incognita world descriptor version");
                int seed = reader.ReadInt32();
                var assemblyId = new System.Guid(reader.ReadBytes(16));
                var settings = reader.ReadBytes(HashSize);
                int count = reader.ReadUInt16();
                if (count == 0 || count > MaxIslands || count * (sizeof(byte) + sizeof(float) * 3) > stream.Length - stream.Position)
                    throw new InvalidDataException("Invalid Terra Incognita island count");
                var layout = new List<Island>(count);
                for (int i = 0; i < count; i++)
                {
                    string name = ReadIslandName(reader, stream);
                    if (stream.Length - stream.Position < sizeof(float) * 3)
                        throw new InvalidDataException("Truncated Terra Incognita island record");
                    float x = reader.ReadSingle();
                    float z = reader.ReadSingle();
                    float yaw = reader.ReadSingle();
                    if (string.IsNullOrEmpty(name) || !Finite(x) || !Finite(z) || !Finite(yaw))
                        throw new InvalidDataException("Invalid Terra Incognita island record");
                    layout.Add(new Island(name, x, z, yaw));
                }
                if (stream.Position != stream.Length)
                    throw new InvalidDataException("Trailing Terra Incognita world descriptor bytes");
                return new World(seed, assemblyId, settings, layout);
            }
        }

        private static void WriteIslandName(BinaryWriter writer, string name)
        {
            byte[] bytes = StrictUtf8.GetBytes(name ?? "");
            if (bytes.Length == 0 || bytes.Length > MaxIslandNameBytes)
                throw new InvalidDataException("Terra Incognita island name is invalid");
            writer.Write((byte)bytes.Length);
            writer.Write(bytes);
        }

        private static string ReadIslandName(BinaryReader reader, MemoryStream stream)
        {
            if (stream.Length - stream.Position < sizeof(byte))
                throw new InvalidDataException("Truncated Terra Incognita island name");
            int length = reader.ReadByte();
            if (length == 0 || length > MaxIslandNameBytes || length > stream.Length - stream.Position)
                throw new InvalidDataException("Invalid Terra Incognita island name length");
            byte[] bytes = reader.ReadBytes(length);
            try { return StrictUtf8.GetString(bytes); }
            catch (DecoderFallbackException) { throw new InvalidDataException("Invalid UTF-8 in Terra Incognita island name"); }
        }

        private static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);

        private static byte[] SettingsHash()
        {
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream))
            using (var sha = SHA256.Create())
            {
                foreach (var key in _config.Keys.OrderBy(key => key.Section, StringComparer.Ordinal).ThenBy(key => key.Key, StringComparer.Ordinal))
                {
                    if (key.Key == "WorldSeed" || key.Key == "RandomSeedPerGame") continue;
                    var setting = _config[key];
                    if (setting.SettingType == typeof(KeyboardShortcut)) continue;
                    writer.Write(key.Section);
                    writer.Write(key.Key);
                    writer.Write(setting.GetSerializedValue());
                }
                writer.Flush();
                stream.Position = 0;
                return sha.ComputeHash(stream);
            }
        }

        private static bool TryCaptureLayout(out List<Island> result)
        {
            result = null;
            var root = Refs.shiftingWorld;
            if (root == null || !CoordSpace.Ready) return false;
            var islands = new List<Island>();
            foreach (Transform child in root)
                if (child != null && child.name.StartsWith(IslandPrefix, StringComparison.Ordinal))
                {
                    string shortName = TrimIslandName(child.name.Substring(IslandPrefix.Length));
                    if (shortName.Length == 0) shortName = "island";
                    Vector3 world = CoordSpace.LocalToReal(child.position);
                    islands.Add(new Island(shortName, world.x, world.z, child.localEulerAngles.y));
                }
            if (islands.Count == 0) return false;
            result = islands;
            return true;
        }

        private static string TrimIslandName(string name)
        {
            if (string.IsNullOrEmpty(name)) return "";
            if (StrictUtf8.GetByteCount(name) <= MaxIslandNameBytes) return name;
            char[] chars = name.ToCharArray();
            int len = chars.Length;
            while (len > 0 && StrictUtf8.GetByteCount(chars, 0, len) > MaxIslandNameBytes)
            {
                len--;
                if (len > 0 && char.IsHighSurrogate(chars[len - 1])) len--;
            }
            return new string(chars, 0, len);
        }

        // Compare real-space coordinates order-independently with a small tolerance so accumulated
        // floating-origin rounding drift across shifts never causes a false mismatch or flips ties.
        private static bool LayoutsMatch(List<Island> host, List<Island> local)
        {
            if (host == null || local == null || host.Count != local.Count) return false;
            var matched = new bool[local.Count];
            for (int i = 0; i < host.Count; i++)
            {
                var h = host[i];
                bool found = false;
                for (int j = 0; j < local.Count; j++)
                {
                    if (matched[j]) continue;
                    var l = local[j];
                    if (!string.Equals(h.Name, l.Name, StringComparison.Ordinal)) continue;
                    if (Mathf.Abs(h.X - l.X) > PositionTolerance || Mathf.Abs(h.Z - l.Z) > PositionTolerance) continue;
                    if (Mathf.Abs(Mathf.DeltaAngle(h.Yaw, l.Yaw)) > YawTolerance) continue;
                    matched[j] = true;
                    found = true;
                    break;
                }
                if (!found) return false;
            }
            return true;
        }

        private sealed class World
        {
            internal readonly int Seed;
            internal readonly System.Guid AssemblyId;
            internal readonly byte[] Settings;
            internal readonly List<Island> Layout;

            internal World(int seed, System.Guid assemblyId, byte[] settings, List<Island> layout)
            {
                Seed = seed;
                AssemblyId = assemblyId;
                Settings = settings;
                Layout = layout;
            }
        }

        private readonly struct Island
        {
            internal readonly string Name;
            internal readonly float X, Z, Yaw;
            internal Island(string name, float x, float z, float yaw) { Name = name; X = x; Z = z; Yaw = yaw; }
        }
    }
}
