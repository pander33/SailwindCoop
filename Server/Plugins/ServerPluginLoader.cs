using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using SailwindCoop.Server.Contracts;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Server
{
    internal sealed class PluginLoadContext : AssemblyLoadContext
    {
        private readonly AssemblyDependencyResolver _resolver;
        private readonly string _hostAssemblyName;
        private readonly string _contractsAssemblyName;

        public PluginLoadContext(string pluginPath)
            : base(name: Path.GetFileNameWithoutExtension(pluginPath), isCollectible: true)
        {
            _resolver = new AssemblyDependencyResolver(pluginPath);
            _hostAssemblyName = typeof(WorldServerHost).Assembly.GetName().Name;
            _contractsAssemblyName = typeof(IServerPlugin).Assembly.GetName().Name;
        }

        protected override Assembly Load(AssemblyName assemblyName)
        {
            if (assemblyName == null) return null;
            if (string.Equals(assemblyName.Name, _contractsAssemblyName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(assemblyName.Name, _hostAssemblyName, StringComparison.OrdinalIgnoreCase) ||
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

    internal sealed class PluginAlcLease : IDisposable
    {
        private LoadedAlcHandle _shared;
        public PluginAlcLease(LoadedAlcHandle shared)
        {
            _shared = shared;
            _shared.AddRef();
        }
        public void Dispose()
        {
            LoadedAlcHandle h = _shared;
            _shared = null;
            h?.Dispose();
        }
    }

    internal sealed class DiscoveredV4Candidate
    {
        public IServerPlugin Plugin;
        public IDisposable Lease;
        public string FileName = "";
        public PluginPermission? ManifestPermissionCap;
        public List<string> RequiredDependencies = new List<string>();
    }

    /// <summary>
    /// Isolated .NET 10 assembly loader supporting both API v4 (<see cref="IServerPlugin"/>)
    /// and legacy API v1-v3 (<see cref="ISailwindServerPlugin"/>) extensions.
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
            var discoveredV4 = new List<DiscoveredV4Candidate>();
            var scanHandles = new List<LoadedAlcHandle>();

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

                PluginPermission? manifestPermCap = TryReadManifestPermissions(dllPath, log, out bool manifestInvalid);
                if (manifestInvalid)
                {
                    log?.Invoke("[ServerPluginLoader] Skipped plugin DLL \"" + fileName + "\" due to invalid or unsafe permission manifest.");
                    continue;
                }

                PluginLoadContext alc = null;
                LoadedAlcHandle sharedHandle = null;
                bool registeredAny = false;
                try
                {
                    alc = new PluginLoadContext(dllPath);
                    Assembly asm = alc.LoadFromAssemblyPath(dllPath);
                    Type[] types = GetExportedTypesSafe(asm);
                    sharedHandle = new LoadedAlcHandle(alc);

                    for (int t = 0; t < types.Length; t++)
                    {
                        Type candidate = types[t];
                        if (candidate.IsAbstract || candidate.IsInterface) continue;

                        if (typeof(IServerPlugin).IsAssignableFrom(candidate))
                        {
                            if (!(Activator.CreateInstance(candidate) is IServerPlugin v4Plugin))
                                continue;

                            if (!registeredAny)
                            {
                                // Hold a temporary scan ref until LoadFromConfig finishes registering v4 plugins.
                                // If all v4 plugins in this DLL are skipped or fail, releasing the scan ref unloads the ALC immediately.
                                sharedHandle.AddRef();
                                scanHandles.Add(sharedHandle);
                                registeredAny = true;
                            }
                            var lease = new PluginAlcLease(sharedHandle);

                            var depGuids = new List<string>();
                            PluginDependencySpec[] deps = v4Plugin.Metadata?.Dependencies;
                            if (deps != null)
                            {
                                for (int d = 0; d < deps.Length; d++)
                                {
                                    if (deps[d] != null && !deps[d].Optional && !string.IsNullOrWhiteSpace(deps[d].Guid))
                                        depGuids.Add(deps[d].Guid.Trim());
                                }
                            }
                            discoveredV4.Add(new DiscoveredV4Candidate
                            {
                                Plugin = v4Plugin,
                                Lease = lease,
                                FileName = fileName,
                                ManifestPermissionCap = manifestPermCap,
                                RequiredDependencies = depGuids,
                            });
                            continue;
                        }

                        if (typeof(ISailwindServerPlugin).IsAssignableFrom(candidate))
                        {
                            if (!(Activator.CreateInstance(candidate) is ISailwindServerPlugin plugin))
                                continue;

                            var legacyLease = new PluginAlcLease(sharedHandle);
                            try
                            {
                                host.RegisterServerPlugin(plugin, legacyLease);
                                if (!registeredAny)
                                {
                                    sharedHandle.AddRef();
                                    _handles.Add(sharedHandle);
                                    registeredAny = true;
                                }
                                loadedNow++;
                                LoadedCount++;
                            }
                            catch
                            {
                                legacyLease.Dispose();
                                throw;
                            }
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

            if (discoveredV4.Count > 0)
            {
                var preloadedGuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                host.CollectActiveV4PluginGuids(preloadedGuids);
                List<DiscoveredV4Candidate> ordered = TopologicalSortV4(discoveredV4, preloadedGuids, log);
                var loadedGuids = new HashSet<string>(preloadedGuids, StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < ordered.Count; i++)
                {
                    DiscoveredV4Candidate c = ordered[i];
                    bool missingDep = false;
                    for (int d = 0; d < c.RequiredDependencies.Count; d++)
                    {
                        if (!loadedGuids.Contains(c.RequiredDependencies[d]))
                        {
                            log?.Invoke("[ServerPluginLoader] Skipping v4 plugin \"" + c.FileName + "\": required dependency \"" + c.RequiredDependencies[d] + "\" is missing or failed to load.");
                            c.Lease.Dispose();
                            missingDep = true;
                            break;
                        }
                    }
                    if (missingDep) continue;
                    try
                    {
                        host.RegisterServerPluginV4(c.Plugin, c.ManifestPermissionCap, c.Lease, startImmediately: false);
                        string g = c.Plugin.Metadata?.Guid;
                        if (!string.IsNullOrWhiteSpace(g)) loadedGuids.Add(g.Trim());
                    }
                    catch (Exception ex)
                    {
                        log?.Invoke("[ServerPluginLoader] Failed to initialize v4 plugin \"" + c.FileName + "\": " + ex.Message);
                        c.Lease.Dispose();
                    }
                }
                host.StartPendingV4Plugins();
                foreach (var candidate in ordered)
                {
                    if (!host.IsV4Started(candidate.Plugin)) continue;
                    loadedNow++;
                    LoadedCount++;
                }
            }

            // Release temporary scan references; surviving v4 plugins own their own PluginAlcLease.
            for (int i = 0; i < scanHandles.Count; i++)
                scanHandles[i].Dispose();

            return loadedNow;
        }

        private static Type[] GetExportedTypesSafe(Assembly asm)
        {
            try
            {
                return asm.GetExportedTypes();
            }
            catch (ReflectionTypeLoadException rtle)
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
                return valid.ToArray();
            }
        }

        private static List<DiscoveredV4Candidate> TopologicalSortV4(List<DiscoveredV4Candidate> items, HashSet<string> preloadedGuids, Action<string> log)
        {
            var byGuid = new Dictionary<string, DiscoveredV4Candidate>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < items.Count; i++)
            {
                string g = items[i].Plugin.Metadata?.Guid ?? "";
                if (!string.IsNullOrWhiteSpace(g))
                    byGuid[g.Trim()] = items[i];
            }

            var result = new List<DiscoveredV4Candidate>(items.Count);
            var visited = new HashSet<DiscoveredV4Candidate>();
            var visiting = new HashSet<DiscoveredV4Candidate>();

                var cyclic = new HashSet<DiscoveredV4Candidate>();

                bool Visit(DiscoveredV4Candidate node)
                {
                    if (visited.Contains(node)) return !cyclic.Contains(node);
                    if (!visiting.Add(node))
                    {
                        log?.Invoke("[ServerPluginLoader] Cyclic dependency detected involving " + (node.Plugin.Metadata?.Guid ?? node.FileName));
                        cyclic.Add(node);
                        return false;
                    }
                    bool ok = true;
                    for (int d = 0; d < node.RequiredDependencies.Count; d++)
                    {
                        string depGuid = node.RequiredDependencies[d];
                        if (byGuid.TryGetValue(depGuid, out DiscoveredV4Candidate dep))
                        {
                            if (!Visit(dep)) ok = false;
                        }
                        else if (preloadedGuids != null && preloadedGuids.Contains(depGuid))
                        {
                            continue;
                        }
                        else
                        {
                            log?.Invoke("[ServerPluginLoader] Warning: plugin " + (node.Plugin.Metadata?.Guid ?? node.FileName) + " missing required dependency " + depGuid);
                            ok = false;
                        }
                    }
                    visiting.Remove(node);
                    visited.Add(node);
                    if (ok)
                        result.Add(node);
                    else
                    {
                        cyclic.Add(node);
                        node.Lease.Dispose();
                    }
                    return ok;
                }

                for (int i = 0; i < items.Count; i++)
                    Visit(items[i]);

                return result;
        }

        private static PluginPermission? TryReadManifestPermissions(string dllPath, Action<string> log, out bool manifestInvalid)
        {
            manifestInvalid = false;
            string manifestPath = Path.ChangeExtension(dllPath, ".plugin.json");
            if (!File.Exists(manifestPath))
                return null;

            try
            {
                if ((File.GetAttributes(manifestPath) & FileAttributes.ReparsePoint) != 0)
                {
                    log?.Invoke("[ServerPluginLoader] Rejected symlink/reparse manifest for " + Path.GetFileName(dllPath));
                    manifestInvalid = true;
                    return PluginPermission.None;
                }

                Dictionary<string, object> obj = SimpleJson.ParseObject(File.ReadAllText(manifestPath, Encoding.UTF8));
                if (obj == null || !obj.TryGetValue("permissions", out object permsObj) || !(permsObj is List<object> list))
                {
                    log?.Invoke("[ServerPluginLoader] Rejected manifest without valid \"permissions\" array for " + Path.GetFileName(dllPath));
                    manifestInvalid = true;
                    return PluginPermission.None;
                }

                PluginPermission mask = PluginPermission.None;
                for (int i = 0; i < list.Count; i++)
                {
                    if (!(list[i] is string rawName))
                    {
                        log?.Invoke("[ServerPluginLoader] Rejected non-string permission entry in manifest for " + Path.GetFileName(dllPath));
                        manifestInvalid = true;
                        return PluginPermission.None;
                    }
                    string name = rawName.Trim();
                    if (name.Length == 0)
                    {
                        log?.Invoke("[ServerPluginLoader] Rejected empty permission entry in manifest for " + Path.GetFileName(dllPath));
                        manifestInvalid = true;
                        return PluginPermission.None;
                    }
                    if (name == "*" || string.Equals(name, "All", StringComparison.OrdinalIgnoreCase))
                    {
                        mask = PluginPermission.All;
                        continue;
                    }
                    if (!char.IsLetter(name[0]) || name.IndexOf(',') >= 0 ||
                        !Enum.TryParse(name, ignoreCase: true, out PluginPermission flag) ||
                        !Enum.IsDefined(typeof(PluginPermission), flag))
                    {
                        log?.Invoke("[ServerPluginLoader] Rejected unknown permission \"" + name + "\" in manifest for " + Path.GetFileName(dllPath));
                        manifestInvalid = true;
                        return PluginPermission.None;
                    }
                    mask |= flag;
                }
                return mask;
            }
            catch (Exception ex)
            {
                log?.Invoke("[ServerPluginLoader] Rejected invalid manifest for " + Path.GetFileName(dllPath) + ": " + ex.Message);
                manifestInvalid = true;
                return PluginPermission.None;
            }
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
