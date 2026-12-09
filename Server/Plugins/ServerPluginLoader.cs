using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.Loader;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Server
{
    internal sealed class PluginLoadContext : AssemblyLoadContext
    {
        private readonly AssemblyDependencyResolver _resolver;
        private readonly string _hostAssemblyName;

        public PluginLoadContext(string pluginPath)
            : base(name: Path.GetFileNameWithoutExtension(pluginPath), isCollectible: true)
        {
            _resolver = new AssemblyDependencyResolver(pluginPath);
            _hostAssemblyName = typeof(WorldServerHost).Assembly.GetName().Name;
        }

        protected override Assembly Load(AssemblyName assemblyName)
        {
            if (assemblyName == null) return null;
            if (string.Equals(assemblyName.Name, _hostAssemblyName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(assemblyName.Name, "LiteNetLib", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            string path = _resolver.ResolveAssemblyToPath(assemblyName);
            if (!string.IsNullOrEmpty(path) && File.Exists(path))
                return LoadFromAssemblyPath(path);

            return null;
        }

        protected override IntPtr LoadUnmanagedDll(string unmanagedDllName)
        {
            string path = _resolver.ResolveUnmanagedDllToPath(unmanagedDllName);
            if (!string.IsNullOrEmpty(path) && File.Exists(path))
                return LoadUnmanagedDllFromPath(path);
            return IntPtr.Zero;
        }
    }

    internal sealed class LoadedAlcHandle : IDisposable
    {
        private PluginLoadContext _alc;
        private int _refs;

        public LoadedAlcHandle(PluginLoadContext alc)
        {
            _alc = alc;
        }

        public void AddRef() => _refs++;

        public void Dispose()
        {
            if (_refs > 0) _refs--;
            if (_refs > 0) return;
            PluginLoadContext alc = _alc;
            _alc = null;
            try { alc?.Unload(); } catch { }
        }
    }

    /// <summary>
    /// Isolated .NET 10 assembly loader for ISailwindServerPlugin extensions.
    /// Compiled only inside SailwindCoop.Server (never included in client SailwindCoop.dll).
    /// </summary>
    public sealed class ServerPluginLoader : IDisposable
    {
        private readonly List<LoadedAlcHandle> _handles = new List<LoadedAlcHandle>();
        private bool _disposed;

        public int LoadedCount { get; private set; }

        public int LoadFromConfig(WorldServerHost host, string baseRootDir, Action<string> log = null)
        {
            if (host == null) throw new ArgumentNullException(nameof(host));
            if (_disposed || host.Config == null || !host.Config.EnableServerPlugins)
                return 0;

            string dir = ResolveConfinedDirectory(baseRootDir, host.Config.ServerPluginsDirectory, log);
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
                return 0;

            string[] dlls = Directory.GetFiles(dir, "*.dll", SearchOption.TopDirectoryOnly);
            Array.Sort(dlls, StringComparer.OrdinalIgnoreCase);

            int loadedNow = 0;
            for (int i = 0; i < dlls.Length; i++)
            {
                string dllPath = Path.GetFullPath(dlls[i]);
                string fileName = Path.GetFileName(dllPath);
                if (fileName.StartsWith("SailwindCoop.", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(fileName, "LiteNetLib.dll", StringComparison.OrdinalIgnoreCase))
                    continue;

                try
                {
                    if ((File.GetAttributes(dllPath) & FileAttributes.ReparsePoint) != 0)
                    {
                        log?.Invoke("[ServerPluginLoader] Rejected symlink/reparse plugin DLL: " + fileName);
                        continue;
                    }
                }
                catch
                {
                    continue;
                }

                PluginLoadContext alc = null;
                LoadedAlcHandle sharedHandle = null;
                bool registeredAny = false;
                try
                {
                    alc = new PluginLoadContext(dllPath);
                    Assembly asm = alc.LoadFromAssemblyPath(dllPath);
                    Type[] types;
                    try
                    {
                        types = asm.GetExportedTypes();
                    }
                    catch (System.Reflection.ReflectionTypeLoadException rtle)
                    {
                        Type[] raw = rtle.Types;
                        var valid = new List<Type>(raw != null ? raw.Length : 0);
                        if (raw != null)
                        {
                            for (int ti = 0; ti < raw.Length; ti++)
                            {
                                if (raw[ti] != null && raw[ti].IsPublic)
                                    valid.Add(raw[ti]);
                            }
                        }
                        types = valid.ToArray();
                    }
                    sharedHandle = new LoadedAlcHandle(alc);

                    for (int t = 0; t < types.Length; t++)
                    {
                        Type candidate = types[t];
                        if (candidate.IsAbstract || candidate.IsInterface) continue;
                        if (!typeof(ISailwindServerPlugin).IsAssignableFrom(candidate)) continue;

                        if (!(Activator.CreateInstance(candidate) is ISailwindServerPlugin plugin))
                            continue;

                        sharedHandle.AddRef();
                        try
                        {
                            host.RegisterServerPlugin(plugin, sharedHandle);
                            if (!registeredAny)
                            {
                                sharedHandle.AddRef(); // Reserve loader handle ref so Dispose order stays safe
                                _handles.Add(sharedHandle);
                                registeredAny = true;
                            }
                            loadedNow++;
                            LoadedCount++;
                        }
                        catch
                        {
                            sharedHandle.Dispose();
                            throw;
                        }
                    }

                    if (!registeredAny)
                    {
                        try { alc.Unload(); } catch { }
                    }
                }
                catch (Exception ex)
                {
                    log?.Invoke("[ServerPluginLoader] Failed to load \"" + fileName + "\": " + ex.Message);
                    if (!registeredAny)
                    {
                        try { alc?.Unload(); } catch { }
                    }
                }
            }

            return loadedNow;
        }

        internal static string ResolveConfinedDirectory(string baseRootDir, string configuredDir, Action<string> log)
        {
            string raw = string.IsNullOrWhiteSpace(configuredDir) ? "server_plugins" : configuredDir.Trim();
            if (raw.StartsWith("\\\\", StringComparison.Ordinal) ||
                raw.StartsWith("//", StringComparison.Ordinal) ||
                raw.StartsWith("/\\", StringComparison.Ordinal) ||
                raw.StartsWith("\\/", StringComparison.Ordinal) ||
                raw.StartsWith("\\", StringComparison.Ordinal) ||
                (raw.Length >= 2 && raw[1] == ':' && (raw.Length < 3 || (raw[2] != '\\' && raw[2] != '/'))))
            {
                log?.Invoke("[ServerPluginLoader] Rejected UNC/relative-drive ServerPluginsDirectory: " + raw);
                return "";
            }

            string rootFull = TrimNonRootSep(Path.GetFullPath(string.IsNullOrWhiteSpace(baseRootDir) ? AppContext.BaseDirectory : baseRootDir));
            string resolved = Path.IsPathRooted(raw)
                ? Path.GetFullPath(raw)
                : Path.GetFullPath(Path.Combine(rootFull, raw));

            if (resolved.StartsWith("\\\\", StringComparison.Ordinal) || resolved.StartsWith("//", StringComparison.Ordinal))
            {
                log?.Invoke("[ServerPluginLoader] Rejected resolved UNC ServerPluginsDirectory: " + raw);
                return "";
            }

            string rootWithSep = rootFull.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal)
                ? rootFull
                : rootFull + Path.DirectorySeparatorChar;
            StringComparison pathCmp = Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!resolved.StartsWith(rootWithSep, pathCmp) &&
                !string.Equals(TrimNonRootSep(resolved), rootFull, pathCmp))
            {
                log?.Invoke("[ServerPluginLoader] Rejected path outside confined server root: " + raw);
                return "";
            }

            try
            {
                string walk = resolved;
                while (!string.IsNullOrEmpty(walk))
                {
                    if (new DirectoryInfo(walk).LinkTarget != null || new FileInfo(walk).LinkTarget != null)
                    {
                        log?.Invoke("[ServerPluginLoader] Rejected symlink target: " + walk);
                        return "";
                    }
                    try
                    {
                        FileAttributes attrs = File.GetAttributes(walk);
                        if ((attrs & FileAttributes.ReparsePoint) != 0)
                        {
                            log?.Invoke("[ServerPluginLoader] Rejected symlink/reparse directory segment: " + walk);
                            return "";
                        }
                    }
                    catch (FileNotFoundException) { }
                    catch (DirectoryNotFoundException) { }

                    if (string.Equals(TrimNonRootSep(walk), rootFull, pathCmp))
                        break;
                    DirectoryInfo parent = Directory.GetParent(walk);
                    if (parent == null) break;
                    walk = parent.FullName;
                }
            }
            catch
            {
                return "";
            }

            return resolved;
        }

        private static string TrimNonRootSep(string fullPath)
        {
            string root = Path.GetPathRoot(fullPath) ?? "";
            return fullPath.Length > root.Length
                ? fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                : fullPath;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            for (int i = _handles.Count - 1; i >= 0; i--)
                _handles[i].Dispose();
            _handles.Clear();
        }
    }
}
