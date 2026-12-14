using System;
using System.Collections.Generic;
using System.Text;
using SailwindCoop.Server.Contracts;

namespace MySailwindPlugin
{
    /// <summary>
    /// Minimal .NET 10 Server Plugin API v4 template.
    /// Build with: dotnet build Tools/ServerPluginTemplate/MySailwindPlugin.csproj -c Release
    /// Deploy bin/Release/MySailwindPlugin.dll + MySailwindPlugin.plugin.json to server_plugins/.
    /// </summary>
    public sealed class MySailwindPlugin : ServerPluginBase
    {
        public const string PluginId = "com.example.mysailwindplugin";
        private const ushort PingRpcMessageId = 1;

        private IPluginContext _ctx;
        private int _joinedCount;
        private string _welcomeMessage = "Welcome aboard!";

        public override PluginMetadata Metadata => new PluginMetadata
        {
            Guid = PluginId,
            DisplayName = "My Sailwind Server Plugin",
            Version = "1.0.0",
            ApiVersion = PluginMetadata.CurrentApiVersion,
            RequestedPermissions =
                PluginPermission.WorldRead |
                PluginPermission.WorldControl |
                PluginPermission.CustomCommands |
                PluginPermission.PanelRpc |
                PluginPermission.FileStorage |
                PluginPermission.ModNetwork,
        };

        public override void OnLoad(IPluginContext context)
        {
            _ctx = context;

            // Load or initialize confined JSON config in <worldDir>/plugin_data/<guid>/config.json
            Dictionary<string, object> cfg = context.Storage.LoadJsonConfig("config.json");
            if (cfg.TryGetValue("welcomeMessage", out object rawMsg) && rawMsg is string s && !string.IsNullOrWhiteSpace(s))
            {
                _welcomeMessage = s.Trim();
            }
            else
            {
                cfg["welcomeMessage"] = _welcomeMessage;
                context.Storage.SaveJsonConfig("config.json", cfg);
            }

            // Register a custom admin/console command
            context.Commands.RegisterCommand(
                "myplugin",
                (cmd, args) => "MySailwindPlugin active. Joined since boot: " + _joinedCount + ", playing: " + context.World.GetOnlinePeers().Count,
                usage: "myplugin",
                description: "Displays sample plugin stats.");

            // Expose a custom status section & RPC action for sailwind-server-panel
            context.Panel.RegisterStatusContributor("stats", () => new Dictionary<string, object>
            {
                ["joinedSinceBoot"] = _joinedCount,
                ["welcomeMessage"] = _welcomeMessage,
            });
            context.Panel.RegisterRpcAction("myplugin.ping", req => new Dictionary<string, object>
            {
                ["ok"] = true,
                ["joinedSinceBoot"] = _joinedCount,
            });

            // Optional companion client mod RPC endpoint (clients discover it via handle.HasServerEndpoint)
            context.ModNet.RegisterRpcHandler(PluginId, schemaVersion: 1, PingRpcMessageId, (sender, reqPayload) =>
            {
                return Encoding.UTF8.GetBytes("pong:" + sender.PlayerName);
            });
        }

        public override void OnStart(IPluginContext context)
        {
            context.Events.Subscribe<PeerJoinedEvent>(evt =>
            {
                _joinedCount++;
                context.Control.SendNoticeToPlayer(evt.Peer.NetId, ContractNoticeKind.Info, _welcomeMessage);
            });

            context.Events.Subscribe<WorldDayChangedEvent>(evt =>
            {
                context.Logger.Info("Dawn of day " + evt.NewDay + " (" + context.World.GetVessels().Count + " vessels tracked).");
            });

            context.Scheduler.RunEvery(60000L, dtSec =>
            {
                // Periodic heartbeat on the server thread (auto-cancelled on plugin stop/fault)
            });
        }

        public override void OnStop()
        {
            _ctx?.Logger.Info("Stopped cleanly.");
        }
    }
}
