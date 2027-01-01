using System;
using System.Collections.Generic;
using LiteNetLib;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    public sealed class AdminCommandRegistration
    {
        public string Name = "";
        public string[] Aliases = Array.Empty<string>();
        public string Usage = "";
        public string Description = "";
        public bool RequiresAdmin = true;
        public string OwnerKey = "";
        public Func<string, string, string> Execute;
        public Action<Exception> FaultHandler;
        internal Func<bool> OwnerActive;
    }

    public sealed class PanelStatusContributorRegistration
    {
        public string PluginGuid = "";
        public string Key = "";
        public Func<Dictionary<string, object>> BuildSection;
        public Action<Exception> FaultHandler;
        internal Func<bool> OwnerActive;
    }

    public sealed class PanelRpcRegistration
    {
        public string PluginGuid = "";
        public string ActionName = "";
        public Func<Dictionary<string, object>, Dictionary<string, object>> Handler;
        public Action<Exception> FaultHandler;
        internal Func<bool> OwnerActive;
    }

    /// <summary>
    /// Extensible registry for console/admin commands shared by built-in commands and server plugins.
    /// </summary>
    public sealed class AdminCommandService
    {
        private readonly WorldServerHost _host;
        private readonly Dictionary<string, AdminCommandRegistration> _byName =
            new Dictionary<string, AdminCommandRegistration>(StringComparer.OrdinalIgnoreCase);

        public AdminCommandService(WorldServerHost host)
        {
            _host = host ?? throw new ArgumentNullException(nameof(host));
        }

        public void RegisterCommand(AdminCommandRegistration registration)
        {
            if (registration == null) throw new ArgumentNullException(nameof(registration));
            if (string.IsNullOrWhiteSpace(registration.Name)) throw new ArgumentException("Command name is required.", nameof(registration));
            if (registration.Execute == null) throw new ArgumentNullException(nameof(registration.Execute));

            // Validate the entire primary/alias group before changing any route. Otherwise
            // a single colliding alias can leave a partly installed registration on failure.
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { registration.Name.Trim() };
            if (registration.Aliases != null)
            {
                for (int i = 0; i < registration.Aliases.Length; i++)
                {
                    string alias = registration.Aliases[i];
                    if (!string.IsNullOrWhiteSpace(alias))
                        names.Add(alias.Trim());
                }
            }
            foreach (string name in names)
                if (_byName.TryGetValue(name, out var existing) &&
                    !string.Equals(existing.OwnerKey ?? "", registration.OwnerKey ?? "", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Command name already registered by another owner: " + name);

            foreach (string name in names)
                _byName[name] = registration;
        }

        public void UnregisterOwner(string ownerKey)
        {
            if (string.IsNullOrEmpty(ownerKey)) return;
            var remove = new List<string>();
            foreach (var kv in _byName)
            {
                if (string.Equals(kv.Value.OwnerKey, ownerKey, StringComparison.OrdinalIgnoreCase))
                    remove.Add(kv.Key);
            }
            for (int i = 0; i < remove.Count; i++)
                _byName.Remove(remove[i]);
        }

        public bool TryExecuteRegistered(string command, string args, out string reply)
        {
            reply = "";
            if (string.IsNullOrWhiteSpace(command)) return false;
            if (!_byName.TryGetValue(command.Trim(), out AdminCommandRegistration reg) ||
                reg.OwnerActive?.Invoke() == false)
                return false;

            try
            {
                reply = reg.Execute(command.Trim(), args ?? "") ?? "OK";
                return true;
            }
            catch (Exception ex)
            {
                if (reg.FaultHandler != null)
                {
                    try { reg.FaultHandler(ex); } catch { }
                }
                reply = "Command error: " + ex.Message;
                return true;
            }
        }

        public IReadOnlyList<AdminCommandRegistration> GetUniqueRegistrations()
        {
            var seen = new HashSet<AdminCommandRegistration>();
            var list = new List<AdminCommandRegistration>();
            foreach (AdminCommandRegistration reg in _byName.Values)
            {
                if (reg.OwnerActive?.Invoke() != false && seen.Add(reg))
                    list.Add(reg);
            }
            return list;
        }

        public string Execute(string commandLine) => _host.ExecuteAdminCommand(commandLine);
    }

    /// <summary>
    /// Extensible service for panel status JSON contributions and custom __panel_rpc actions.
    /// </summary>
    public sealed class PanelExtensionService
    {
        private readonly WorldServerHost _host;
        private readonly List<PanelStatusContributorRegistration> _statusContributors = new List<PanelStatusContributorRegistration>();
        private readonly Dictionary<string, PanelRpcRegistration> _rpcHandlers =
            new Dictionary<string, PanelRpcRegistration>(StringComparer.OrdinalIgnoreCase);

        public PanelExtensionService(WorldServerHost host)
        {
            _host = host ?? throw new ArgumentNullException(nameof(host));
        }

        public void RegisterStatusContributor(PanelStatusContributorRegistration contributor)
        {
            if (contributor == null) throw new ArgumentNullException(nameof(contributor));
            if (string.IsNullOrWhiteSpace(contributor.PluginGuid) || contributor.BuildSection == null)
                throw new ArgumentException("Contributor requires PluginGuid and BuildSection.");
            _statusContributors.Add(contributor);
        }

        private static readonly HashSet<string> ReservedPanelRpcActions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "list", "detail", "preview", "apply", "operation", "checkpoint",
            "trash", "quarantine", "restore", "recover", "level", "repair", "drain",
            "refloat", "teleport", "rescue_bundle",
            "purge", "transfer", "move", "set-owner", "delete", "sweep", "batch",
            "unclaim", "reassign", "evacuate", "close",
            "vessel", "item", "house", "player", "dice", "world",
        };

        internal static bool IsReservedPanelRpcAction(string action)
            => !string.IsNullOrWhiteSpace(action) && ReservedPanelRpcActions.Contains(action.Trim());

        public void RegisterRpcHandler(PanelRpcRegistration registration)
        {
            if (registration == null) throw new ArgumentNullException(nameof(registration));
            if (string.IsNullOrWhiteSpace(registration.ActionName) || registration.Handler == null)
                throw new ArgumentException("RPC registration requires ActionName and Handler.");

            string action = registration.ActionName.Trim();
            if (ReservedPanelRpcActions.Contains(action))
                throw new InvalidOperationException("Cannot override reserved built-in panel RPC action: " + action);
            if (_rpcHandlers.TryGetValue(action, out var existing) &&
                !string.Equals(existing.PluginGuid ?? "", registration.PluginGuid ?? "", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Panel RPC action already registered by another owner: " + action);

            _rpcHandlers[action] = registration;
            _host.RegisterPanelRpcHandler(action, req =>
            {
                if (!_rpcHandlers.TryGetValue(action, out var current) || !ReferenceEquals(current, registration) ||
                    registration.OwnerActive?.Invoke() == false)
                    return WorldServerHost.AdminError("plugin_unavailable");
                try
                {
                    return registration.Handler(req) ?? new Dictionary<string, object>(StringComparer.Ordinal) { ["ok"] = true };
                }
                catch (Exception ex)
                {
                    if (registration.FaultHandler != null)
                    {
                        try { registration.FaultHandler(ex); } catch { }
                    }
                    return WorldServerHost.AdminError(ex.Message ?? "plugin_rpc_failed");
                }
            });
        }

        public void UnregisterOwner(string pluginGuid)
        {
            if (string.IsNullOrEmpty(pluginGuid)) return;
            for (int i = _statusContributors.Count - 1; i >= 0; i--)
            {
                if (string.Equals(_statusContributors[i].PluginGuid, pluginGuid, StringComparison.OrdinalIgnoreCase))
                    _statusContributors.RemoveAt(i);
            }
            var removeRpc = new List<string>();
            foreach (var kv in _rpcHandlers)
            {
                if (string.Equals(kv.Value.PluginGuid, pluginGuid, StringComparison.OrdinalIgnoreCase))
                    removeRpc.Add(kv.Key);
            }
            for (int i = 0; i < removeRpc.Count; i++)
            {
                _rpcHandlers.Remove(removeRpc[i]);
                _host.UnregisterPanelRpcHandler(removeRpc[i]);
            }
        }

        public Dictionary<string, object> CollectPluginStatusSections()
        {
            if (_statusContributors.Count == 0)
                return null;

            // A callback or its fault handler can synchronously unregister an entire
            // dependency chain. Iterate a stable snapshot, but never call retired entries.
            var sections = new List<KeyValuePair<PanelStatusContributorRegistration, Dictionary<string, object>>>();
            foreach (PanelStatusContributorRegistration c in _statusContributors.ToArray())
            {
                if (!IsCurrentContributor(c)) continue;
                try
                {
                    Dictionary<string, object> section = c.BuildSection();
                    if (section != null && IsCurrentContributor(c))
                        sections.Add(new KeyValuePair<PanelStatusContributorRegistration, Dictionary<string, object>>(c, section));
                }
                catch (Exception ex)
                {
                    if (c.FaultHandler != null)
                    {
                        try { c.FaultHandler(ex); } catch { }
                    }
                }
            }

            // A later contributor may invalidate an earlier successful section as well.
            var result = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (var section in sections)
            {
                PanelStatusContributorRegistration c = section.Key;
                if (!IsCurrentContributor(c)) continue;
                string key = string.IsNullOrWhiteSpace(c.Key) ? c.PluginGuid : (c.PluginGuid + ":" + c.Key);
                result[key] = section.Value;
            }
            return result.Count > 0 ? result : null;
        }

        private bool IsCurrentContributor(PanelStatusContributorRegistration contributor) =>
            _statusContributors.Contains(contributor) && contributor.OwnerActive?.Invoke() != false;
    }
}
