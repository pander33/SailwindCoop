using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Server
{
    internal static class OfflineMaintenanceCli
    {
        public static int InspectSaveFile(string path)
        {
            try
            {
                if (!File.Exists(path))
                {
                    Console.Error.WriteLine("Save file not found: " + path);
                    return 2;
                }
                byte[] bytes = File.ReadAllBytes(path);
                if (!VanillaSaveImporter.TryParse(bytes, out ParsedVanillaSave parsed, out string err))
                {
                    Console.Error.WriteLine("Failed to parse save: " + err);
                    return 3;
                }
                Console.WriteLine("Save=\"" + path + "\" day=" + parsed.GameDay + " time=" + parsed.TimeOfDay.ToString("F2", CultureInfo.InvariantCulture) +
                    " lastPort=" + parsed.LastVisitedPort + " objects=" + parsed.Objects.Count + " prefabs=" + parsed.Prefabs.Count);
                if (parsed.HasPlayerPose)
                    Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "  player pos=({0:F1},{1:F1},{2:F1}) rot=({3:F3},{4:F3},{5:F3},{6:F3})",
                        parsed.PlayerPosition.x, parsed.PlayerPosition.y, parsed.PlayerPosition.z,
                        parsed.PlayerRotation.x, parsed.PlayerRotation.y, parsed.PlayerRotation.z, parsed.PlayerRotation.w));
                for (int i = 0; i < parsed.Objects.Count; i++)
                {
                    ParsedSaveObject o = parsed.Objects[i];
                    if (o.HasCustomization || o.ExtraSetting)
                    {
                        Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                            "  obj idx={0} boat={1} extra={2} pos=({3:F1},{4:F1},{5:F1}) rot=({6:F3},{7:F3},{8:F3},{9:F3})",
                            o.SceneIndex, o.HasCustomization, o.ExtraSetting,
                            o.Position.x, o.Position.y, o.Position.z,
                            o.Rotation.x, o.Rotation.y, o.Rotation.z, o.Rotation.w));
                    }
                }
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("Failed to inspect save: " + ex.Message);
                return 3;
            }
        }

        public static int InspectSaveFileJson(string path)
        {
            try
            {
                if (!File.Exists(path))
                {
                    Console.WriteLine(SimpleJson.SerializeObject(new Dictionary<string, object>(StringComparer.Ordinal)
                    {
                        { "valid", false },
                        { "error", "Save file not found: " + path },
                    }, pretty: false));
                    return 2;
                }
                byte[] bytes = File.ReadAllBytes(path);
                if (!VanillaSaveImporter.TryParse(bytes, out ParsedVanillaSave parsed, out string err))
                {
                    Console.WriteLine(SimpleJson.SerializeObject(new Dictionary<string, object>(StringComparer.Ordinal)
                    {
                        { "valid", false },
                        { "error", string.IsNullOrWhiteSpace(err) ? "Failed to parse save." : err },
                    }, pretty: false));
                    return 3;
                }

                bool anyCustomizationSeen = false;
                for (int i = 0; i < parsed.Objects.Count; i++)
                {
                    if (parsed.Objects[i].HasCustomization)
                    {
                        anyCustomizationSeen = true;
                        break;
                    }
                }
                var ownedBoats = new List<object>();
                for (int i = 0; i < parsed.Objects.Count; i++)
                {
                    ParsedSaveObject o = parsed.Objects[i];
                    if (o.SceneIndex <= 0 || o.SceneIndex >= ushort.MaxValue ||
                        WorldPortCatalog.IsHouseSceneIndex((ushort)o.SceneIndex)) continue;
                    bool isOwnedBoat = anyCustomizationSeen
                        ? (o.HasCustomization && o.ExtraSetting)
                        : o.ExtraSetting;
                    if (!isOwnedBoat) continue;
                    ownedBoats.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                    {
                        { "sceneIndex", o.SceneIndex },
                        { "hullName", WorldServerHost.DescribeBoatSceneIndex(o.SceneIndex) },
                        { "x", o.Position.x },
                        { "y", o.Position.y },
                        { "z", o.Position.z },
                    });
                }

                int worldItemCount = 0;
                for (int i = 0; i < parsed.Prefabs.Count; i++)
                {
                    ParsedSavePrefab sp = parsed.Prefabs[i];
                    if (sp == null) continue;
                    if (sp.InventorySlot >= 0 && sp.InventorySlot < 100) continue;
                    worldItemCount++;
                }

                object playerPosObj = parsed.HasPlayerPose
                    ? new Dictionary<string, object>(StringComparer.Ordinal)
                    {
                        { "x", parsed.PlayerPosition.x },
                        { "y", parsed.PlayerPosition.y },
                        { "z", parsed.PlayerPosition.z },
                    }
                    : null;

                Console.WriteLine(SimpleJson.SerializeObject(new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "valid", true },
                    { "error", "" },
                    { "gameDay", Math.Max(1, parsed.GameDay) },
                    { "timeOfDay", parsed.TimeOfDay },
                    { "lastVisitedPort", parsed.LastVisitedPort },
                    { "hasPlayerPose", parsed.HasPlayerPose },
                    { "playerPos", playerPosObj },
                    { "objectCount", parsed.Objects.Count },
                    { "itemCount", worldItemCount },
                    { "ownedBoats", ownedBoats },
                }, pretty: false));
                return 0;
            }
            catch (Exception ex)
            {
                Console.WriteLine(SimpleJson.SerializeObject(new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "valid", false },
                    { "error", ex.Message ?? "Failed to inspect save." },
                }, pretty: false));
                return 3;
            }
        }

        private static string ResolveConfigPath(string configArg, string baseDir)
            => Path.GetFullPath(Path.IsPathRooted(configArg) ? configArg : Path.Combine(baseDir, configArg));

        public static int InspectWorldDirectoryJson(string explicitInspectDir, string configArg, string worldArg, string baseDir, string serverModVersion)
        {
            try
            {
                ServerConfig cfg = null;
                string resolvedWorldDir = !string.IsNullOrWhiteSpace(explicitInspectDir)
                    ? explicitInspectDir
                    : (!string.IsNullOrWhiteSpace(worldArg) ? worldArg : null);

                if (!string.IsNullOrWhiteSpace(configArg))
                {
                    configArg = ResolveConfigPath(configArg, baseDir);
                    string configDirectory = Path.GetDirectoryName(configArg);
                    if (!ServerConfig.TryLoadReadOnlyForWorld(configArg, resolvedWorldDir,
                        configDirectory, out cfg, out string cfgErr))
                    {
                        string msg = string.IsNullOrEmpty(cfgErr) ? ("Configuration file not found: " + configArg) : cfgErr;
                        Console.WriteLine(SimpleJson.SerializeObject(new Dictionary<string, object>(StringComparer.Ordinal)
                        {
                            { "valid", false },
                            { "error", msg },
                        }, pretty: false));
                        return 2;
                    }
                    if (string.IsNullOrWhiteSpace(resolvedWorldDir))
                        resolvedWorldDir = cfg.ResolveWorldDirectory(configDirectory);
                }
                else if (!string.IsNullOrWhiteSpace(resolvedWorldDir))
                {
                    string[] searchPaths = new[]
                    {
                        Path.Combine(resolvedWorldDir, "server.config.json"),
                        Path.Combine(Directory.GetParent(Path.GetFullPath(resolvedWorldDir))?.FullName ?? baseDir, "server.config.json"),
                        Path.Combine(baseDir, "server.config.json"),
                    };
                    for (int i = 0; i < searchPaths.Length && cfg == null; i++)
                    {
                        if (!ServerConfig.TryLoadReadOnlyForWorld(searchPaths[i], resolvedWorldDir, baseDir,
                            out cfg, out string candidateErr) && !string.IsNullOrEmpty(candidateErr))
                        {
                            Console.WriteLine(SimpleJson.SerializeObject(new Dictionary<string, object>(StringComparer.Ordinal)
                            {
                                { "valid", false },
                                { "error", candidateErr },
                            }, pretty: false));
                            return 2;
                        }
                    }
                }
                else
                {
                    string effectiveConfigPath = Path.Combine(baseDir, "server.config.json");
                    if (!ServerConfig.TryLoadReadOnlyForWorld(effectiveConfigPath, null, baseDir,
                        out cfg, out string baseCfgErr) && !string.IsNullOrEmpty(baseCfgErr))
                    {
                        Console.WriteLine(SimpleJson.SerializeObject(new Dictionary<string, object>(StringComparer.Ordinal)
                        {
                            { "valid", false },
                            { "error", baseCfgErr },
                        }, pretty: false));
                        return 2;
                    }
                    resolvedWorldDir = cfg != null ? cfg.ResolveWorldDirectory(baseDir) : Path.Combine(baseDir, "world");
                }

                Dictionary<string, object> payload = WorldServerHost.InspectWorldOfflineObject(resolvedWorldDir, cfg ?? new ServerConfig(), serverModVersion);
                Console.WriteLine(SimpleJson.SerializeObject(payload, pretty: false));
                bool valid = payload.TryGetValue("valid", out object vObj) && vObj is bool b && b;
                return valid ? 0 : 2;
            }
            catch (Exception ex)
            {
                Console.WriteLine(SimpleJson.SerializeObject(new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "valid", false },
                    { "error", ex.Message ?? "Failed to inspect world." },
                }, pretty: false));
                return 3;
            }
        }

        public static int ResetPlayerOffline(string targetIdentifier, string configArg, string worldArg, string baseDir)
        {
            try
            {
                ServerConfig cfg = null;
                string configDir;
                string worldDir;
                if (!string.IsNullOrWhiteSpace(configArg))
                {
                    configArg = ResolveConfigPath(configArg, baseDir);
                    configDir = Path.GetDirectoryName(configArg);
                    if (!ServerConfig.TryLoadReadOnlyForWorld(configArg, worldArg, configDir, out cfg, out string cfgErr))
                    {
                        Console.Error.WriteLine("[SailwindCoop.Server] " + (string.IsNullOrEmpty(cfgErr) ? ("Configuration file not found: " + configArg) : cfgErr));
                        return 2;
                    }
                    worldDir = !string.IsNullOrWhiteSpace(worldArg) ? worldArg : cfg.ResolveWorldDirectory(configDir);
                }
                else if (!string.IsNullOrWhiteSpace(worldArg))
                {
                    worldDir = worldArg;
                    string[] searchPaths = new[]
                    {
                        Path.Combine(worldDir, "server.config.json"),
                        Path.Combine(Directory.GetParent(Path.GetFullPath(worldDir))?.FullName ?? baseDir, "server.config.json"),
                        Path.Combine(baseDir, "server.config.json"),
                    };
                    for (int i = 0; i < searchPaths.Length && cfg == null; i++)
                    {
                        if (!ServerConfig.TryLoadReadOnlyForWorld(searchPaths[i], worldDir, baseDir,
                            out cfg, out string candidateErr) &&
                            !string.IsNullOrEmpty(candidateErr))
                        {
                            Console.Error.WriteLine("[SailwindCoop.Server] " + candidateErr);
                            return 2;
                        }
                    }
                }
                else
                {
                    configDir = baseDir;
                    string defaultCfg = Path.Combine(baseDir, "server.config.json");
                    if (!ServerConfig.TryLoadReadOnlyForWorld(defaultCfg, null, configDir, out cfg, out string cfgErr) &&
                        !string.IsNullOrEmpty(cfgErr))
                    {
                        Console.Error.WriteLine("[SailwindCoop.Server] " + cfgErr);
                        return 2;
                    }
                    cfg = cfg ?? new ServerConfig();
                    worldDir = cfg.ResolveWorldDirectory(configDir);
                }

                if (cfg == null)
                    cfg = new ServerConfig();

                int code = WorldServerHost.RunOfflineResetPlayer(worldDir, cfg, targetIdentifier, out string jsonResult, out string errMsg);
                if (code == 0)
                {
                    Console.WriteLine(jsonResult);
                    return 0;
                }

                if (!string.IsNullOrWhiteSpace(errMsg))
                    Console.Error.WriteLine("[SailwindCoop.Server] " + errMsg);
                return code;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("[SailwindCoop.Server] " + ex.Message);
                return 2;
            }
        }
    }
}
