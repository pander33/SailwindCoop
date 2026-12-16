using SailwindCoop.Server.Contracts;

namespace MySailwindPlugin
{
    // This starter does not modify the world or read/write files.
    public sealed class MySailwindPlugin : ServerPluginBase
    {
        public const string PluginId = "com.example.mysailwindplugin";
        private int _joinedCount;

        public override PluginMetadata Metadata => new PluginMetadata
        {
            Guid = PluginId,
            DisplayName = "My Sailwind Server Plugin",
            Version = "1.0.0",
            ApiVersion = PluginMetadata.CurrentApiVersion,
            RequestedPermissions = PluginPermission.WorldRead | PluginPermission.CustomCommands,
        };

        public override void OnLoad(IPluginContext context)
        {
            context.Commands.RegisterCommand(
                "myplugin",
                (cmd, args) => "Joins since plugin load: " + _joinedCount +
                    ", currently online: " + context.World.GetOnlinePeers().Count,
                usage: "myplugin",
                description: "Displays sample plugin stats.");
        }

        public override void OnStart(IPluginContext context)
        {
            context.Events.Subscribe<PeerJoinedEvent>(_ => _joinedCount++);
        }
    }
}
