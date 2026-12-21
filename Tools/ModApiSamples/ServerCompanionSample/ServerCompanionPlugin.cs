using System;
using System.Collections.Generic;
using System.Text;
using SailwindCoop.Server.Contracts;
using SailwindCoop.Server.Contracts.Atomics;

namespace ServerCompanionSample
{
    /// <summary>
    /// Dedicated .NET 10 server plugin sample targeting SailwindCoop.Server.Contracts (API v4.1):
    /// - Fail-closed manifest permissions;
    /// - Client-interoperable RPC (ModNet.RegisterRpcHandler + HasCompatibleClient);
    /// - Atomic multi-key CAS + WAL state transaction (State.SubmitTransaction + EnumerateKeys);
    /// - Post-commit ItemSpawnedEvent and SleepWarpCompletedEvent subscriptions;
    /// - Declarative AtomicCatalog registration (PluginPermission.CatalogAuthoring).
    /// </summary>
    public sealed class ServerCompanionPlugin : ServerPluginBase
    {
        private const string PluginGuid = "examples.sailwind.servercompanion";
        private const ushort RpcPingId = 200;
        private const ushort KeyGlobalCounter = 1;
        private const ushort KeyLastSleepDay = 2;

        private IPluginContext _ctx;
        private uint _modId;

        public override PluginMetadata Metadata => new PluginMetadata
        {
            Guid = PluginGuid,
            DisplayName = "Server Companion Sample",
            Version = "1.0.0",
            ApiVersion = PluginMetadata.CurrentApiVersion,
            RequestedPermissions =
                PluginPermission.WorldRead |
                PluginPermission.ModNetwork |
                PluginPermission.ModStateWrite |
                PluginPermission.CustomCommands |
                PluginPermission.CatalogAuthoring,
        };

        public override void OnLoad(IPluginContext context)
        {
            _ctx = context;
            _modId = context.ModNet.ComputeModId(PluginGuid);

            context.ModNet.RegisterRpcHandler(PluginGuid, schemaVersion: 1, requestMessageId: RpcPingId, HandleClientRpc);
            context.Events.Subscribe<ItemSpawnedEvent>(OnItemSpawned);
            context.Events.Subscribe<SleepWarpCompletedEvent>(OnSleepWarpCompleted);

            context.Commands.RegisterCommand(
                "companion-stats",
                (args, actor) =>
                {
                    IReadOnlyList<ModStateKeySnapshot> keys = _ctx.State.EnumerateKeys(_modId);
                    return "Companion keys=" + keys.Count + ", day=" + _ctx.World.GameDay;
                },
                usage: "companion-stats",
                description: "Inspect sample companion state keys.");

            if (context.HasPermission(PluginPermission.CatalogAuthoring) && context.AtomicCatalog != null)
            {
                context.AtomicCatalog.Submit(new AtomicProviderPack(
                    providerId: PluginGuid,
                    revision: 1,
                    gameBuild: "1.0.5",
                    items: new[]
                    {
                        new AtomicItemDefinition(PluginGuid + ":sample-token", 1, 1, 24600, PluginGuid + ":projection.generic"),
                    }));
            }
        }

        private byte[] HandleClientRpc(PeerSnapshot sender, byte[] request)
        {
            if (sender == null || !_ctx.ModNet.HasCompatibleClient(sender.NetId, _modId, minSchemaVersion: 1))
                return Array.Empty<byte>();

            _ctx.State.TryGetGlobal(_modId, KeyGlobalCounter, out byte[] prev, out uint rev);
            int next = (prev != null && prev.Length >= 4 ? BitConverter.ToInt32(prev, 0) : 0) + 1;

            var ops = new[]
            {
                new ModStateWriteOpSpec
                {
                    Scope = ContractModStateScope.Global,
                    KeyId = KeyGlobalCounter,
                    Value = BitConverter.GetBytes(next),
                    Visibility = ContractModVisibility.Public,
                    WritePolicy = ContractModWritePolicy.ServerPluginOnly,
                    Persistent = true,
                    ExpectedRevision = rev,
                },
            };

            if (!_ctx.State.SubmitTransaction(_modId, ops, out _, out string err))
            {
                _ctx.Logger.Warning("Companion RPC CAS failed: " + err);
                return Encoding.UTF8.GetBytes("conflict");
            }
            return BitConverter.GetBytes(next);
        }

        private void OnItemSpawned(ItemSpawnedEvent ev)
        {
            if (ev != null && ev.PrefabIndex == 24600)
                _ctx.Logger.Info("Observed custom token spawn #" + ev.ItemId);
        }

        private void OnSleepWarpCompleted(SleepWarpCompletedEvent ev)
        {
            if (ev == null) return;
            _ctx.State.TryWriteState(
                _modId,
                ContractModStateScope.Global,
                KeyLastSleepDay,
                Guid.Empty,
                0u,
                "",
                BitConverter.GetBytes(ev.GameDay),
                ContractModVisibility.Public,
                ContractModWritePolicy.ServerPluginOnly,
                persistent: true,
                delete: false,
                out _);
        }
    }
}
