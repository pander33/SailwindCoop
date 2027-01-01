namespace SailwindCoop.Server.Contracts
{
    public interface IPluginContext
    {
        PluginMetadata Metadata { get; }
        PluginPermission GrantedPermissions { get; }
        bool HasPermission(PluginPermission permission);

        IPluginLogger Logger { get; }
        IServerEventBus Events { get; }
        IPluginServiceRegistry Services { get; }
        IWorldQueryService World { get; }
        IPortCatalogContract Ports { get; }
        IEconomyMutationService Economy { get; }
        IItemMutationService Items { get; }
        IVesselMutationService Vessels { get; }
        IWorldControlService Control { get; }
        IModerationService Moderation { get; }
        IModNetworkService ModNet { get; }
        IModStateService State { get; }
        ICommandRegistry Commands { get; }
        IPanelExtensionContract Panel { get; }
        ISchedulerContract Scheduler { get; }
        IPluginStorageService Storage { get; }
        Atomics.IAtomicCatalogRegistrarV1 AtomicCatalog { get; }
    }

    /// <summary>
    /// Modern API v4 server plugin entry point. Prefer subclassing <see cref="ServerPluginBase"/>.
    /// </summary>
    public interface IServerPlugin
    {
        PluginMetadata Metadata { get; }
        void OnLoad(IPluginContext context);
        void OnStart(IPluginContext context);
        /// <summary>Best-effort cleanup, called once after OnLoad has been invoked even if
        /// startup failed or the plugin is suspended. Required dependents are stopped before
        /// their provider. Optional dependencies may become unavailable while running.</summary>
        void OnStop();
    }

    /// <summary>
    /// Ergonomic base class for v4 server plugins with opt-in lifecycle overrides.
    /// </summary>
    public abstract class ServerPluginBase : IServerPlugin
    {
        public abstract PluginMetadata Metadata { get; }
        public virtual void OnLoad(IPluginContext context) { }
        public virtual void OnStart(IPluginContext context) { }
        public virtual void OnStop() { }
    }
}
