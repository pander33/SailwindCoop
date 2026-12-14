using System;
using System.IO;
using System.Security.Cryptography;

namespace SailwindCoop.Server
{
    internal static class BundledPluginSeeder
    {
        public static void SeedOrUpdate(string baseDir, string configDir, string configuredPluginsDir, Action<string> log)
        {
            try
            {
                string srcDir = Path.Combine(baseDir, "server_plugins");
                if (!Directory.Exists(srcDir) ||
                    new DirectoryInfo(srcDir).LinkTarget != null ||
                    (File.GetAttributes(srcDir) & FileAttributes.ReparsePoint) != 0)
                    return;

                string targetDir = ServerPluginLoader.ResolveConfinedDirectory(configDir, configuredPluginsDir, null);
                if (string.IsNullOrEmpty(targetDir))
                    return;

                StringComparison pathCmp = Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                string srcFull = TrimNonRootSep(Path.GetFullPath(srcDir));
                string targetFull = TrimNonRootSep(Path.GetFullPath(targetDir));
                if (string.Equals(srcFull, targetFull, pathCmp))
                    return;

                Directory.CreateDirectory(targetDir);
                string[] srcDlls = Directory.GetFiles(srcDir, "*.dll", SearchOption.TopDirectoryOnly);
                for (int i = 0; i < srcDlls.Length; i++)
                {
                    string srcPath = Path.GetFullPath(srcDlls[i]);
                    string fileName = Path.GetFileName(srcPath);
                    if (string.IsNullOrEmpty(fileName) ||
                        fileName.StartsWith("SailwindCoop.", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(fileName, "LiteNetLib.dll", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    if (new FileInfo(srcPath).LinkTarget != null ||
                        (File.GetAttributes(srcPath) & FileAttributes.ReparsePoint) != 0)
                        continue;

                    string dstPath = Path.Combine(targetDir, fileName);
                    if (new FileInfo(dstPath).LinkTarget != null)
                        continue;
                    try
                    {
                        if ((File.GetAttributes(dstPath) & FileAttributes.ReparsePoint) != 0)
                            continue;
                    }
                    catch (FileNotFoundException) { }
                    catch (DirectoryNotFoundException) { }

                    if (File.Exists(dstPath + ".removed"))
                        continue;

                    string disabledPath = dstPath + ".disabled";
                    if (File.Exists(disabledPath))
                    {
                        if (new FileInfo(disabledPath).LinkTarget != null ||
                            (File.GetAttributes(disabledPath) & FileAttributes.ReparsePoint) != 0)
                            continue;
                        UpdateFileIfHashDiffers(srcPath, disabledPath, log, fileName + ".disabled");
                        continue;
                    }

                    if (File.Exists(dstPath))
                    {
                        UpdateFileIfHashDiffers(srcPath, dstPath, log, fileName);
                        SeedManifestSidecarIfPresent(srcPath, dstPath, log);
                        continue;
                    }

                    File.Copy(srcPath, dstPath, overwrite: false);
                    log?.Invoke("[ServerPluginLoader] Seeded bundled server plugin: " + fileName);
                    SeedManifestSidecarIfPresent(srcPath, dstPath, log);
                }
            }
            catch (Exception ex)
            {
                log?.Invoke("[ServerPluginLoader] Failed to seed bundled server plugins: " + ex.Message);
            }
        }

        private static void SeedManifestSidecarIfPresent(string srcDllPath, string dstDllPath, Action<string> log)
        {
            string srcManifest = Path.ChangeExtension(srcDllPath, ".plugin.json");
            if (!File.Exists(srcManifest)) return;
            if (new FileInfo(srcManifest).LinkTarget != null ||
                (File.GetAttributes(srcManifest) & FileAttributes.ReparsePoint) != 0)
                return;
            string dstManifest = Path.ChangeExtension(dstDllPath, ".plugin.json");
            if (new FileInfo(dstManifest).LinkTarget != null) return;
            try
            {
                if (File.Exists(dstManifest) && (File.GetAttributes(dstManifest) & FileAttributes.ReparsePoint) != 0)
                    return;
            }
            catch { return; }

            string label = Path.GetFileName(dstManifest);
            if (File.Exists(dstManifest))
                UpdateFileIfHashDiffers(srcManifest, dstManifest, log, label);
            else
                File.Copy(srcManifest, dstManifest, overwrite: false);
        }

        private static string TrimNonRootSep(string fullPath)
        {
            string root = Path.GetPathRoot(fullPath) ?? "";
            return fullPath.Length > root.Length
                ? fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                : fullPath;
        }

        private static void UpdateFileIfHashDiffers(string srcPath, string dstPath, Action<string> log, string label)
        {
            byte[] srcBytes = File.ReadAllBytes(srcPath);
            byte[] dstBytes = File.ReadAllBytes(dstPath);
            byte[] srcHash = SHA256.HashData(srcBytes);
            byte[] dstHash = SHA256.HashData(dstBytes);
            if (CryptographicOperations.FixedTimeEquals(srcHash, dstHash))
                return;

            string tmp = dstPath + "." + Environment.ProcessId + ".tmp";
            File.WriteAllBytes(tmp, srcBytes);
            File.Move(tmp, dstPath, overwrite: true);
            log?.Invoke("[ServerPluginLoader] Updated bundled server plugin: " + label);
        }
    }
}
