using System;
using System.Collections.Generic;

namespace SailwindCoop.Server.Contracts
{
    public interface IPluginLogger
    {
        void Info(string message);
        void Warning(string message);
        void Error(string message);
    }

    public interface IPluginServiceRegistry
    {
        /// <summary>Registers one plugin-owned singleton for this CLR type. Registering the
        /// same instance again is harmless; a different existing registration is rejected.
        /// Custom service contracts must share CLR type identity (for example, entry points in the same plugin DLL).
        /// Independently loaded DLLs have isolated private dependencies.</summary>
        void Register<TService>(TService instance) where TService : class;
        bool TryGet<TService>(out TService service) where TService : class;
    }

    public interface IWorldQueryService
    {
        long CurrentServerTick { get; }
        int GameDay { get; }
        float TimeOfDay { get; }
        string WorldId { get; }
        bool IsPaused { get; }
        int StartRegion { get; }
        ulong EconomyRevision { get; }
        bool IsSingleCrewMode { get; }

        IReadOnlyList<PeerSnapshot> GetOnlinePeers();
        bool TryGetPeerByNetId(uint netId, out PeerSnapshot peer);
        IReadOnlyList<VesselSnapshot> GetVessels();
        IReadOnlyList<PlayerSnapshot> GetPlayers(bool includeOffline = true);
        IReadOnlyList<BubbleSnapshot> GetActiveBubbles();
        EconomySnapshot GetEconomySnapshot();
        IReadOnlyList<ItemSnapshot> GetItems(bool includeTombstones = false);
        bool TryGetItem(uint itemId, out ItemSnapshot item);
        IReadOnlyList<ItemSnapshot> GetNearbyItems(Guid playerId, float radiusMeters = 15f);
        bool TryGetVesselOwnerCrew(Guid vesselId, out Guid crewId);
        bool IsPlayerInVesselCrew(Guid vesselId, Guid playerId);
    }

    public interface IPortCatalogContract
    {
        IReadOnlyList<PortInfoSnapshot> GetVanillaPorts();
        bool TryGetPort(int portIndex, out PortInfoSnapshot port);
        bool FindNearestPort(WorldVec3 realPos, out PortInfoSnapshot nearest, out float distanceMeters);
        bool HasSurveyedAnchorage(int portIndex);
        IReadOnlyList<PierBerthInfo> GetBerthsForPort(int portIndex);
        void RegisterCustomPort(PortInfoSnapshot port, PierBerthInfo[] berths = null, AnchorageInfo anchorage = null);
        void RegisterCustomBerth(int portIndex, PierBerthInfo berth);
        void RegisterCustomAnchorage(int portIndex, AnchorageInfo anchorage);
    }

    public interface IEconomyMutationService
    {
        bool AdjustWallet(Guid playerId, int currencyRegion, int delta, bool allowDebt = false);
        bool AdjustCrewTreasury(Guid crewId, int currencyRegion, int delta, bool allowDebt = false);
        IDisposable RegisterMarketPriceModifier(string modifierId, Func<int, int, float, float> modifier);
        bool CreateContract(
            int originPortId,
            int destinationPortId,
            int goodPrefabIndex,
            int goodCount,
            int totalPrice,
            int currencyIndex,
            int dueDay,
            Guid crewId,
            out Guid contractId,
            out string error);
        bool CompleteContract(Guid contractId, out string error);
    }

    public interface IItemMutationService
    {
        bool SpawnItem(
            int prefabIndex,
            ContractItemPlacementKind placement,
            Guid vesselId,
            WorldVec3 pos,
            WorldQuat rot,
            Guid ownerPlayerId,
            Guid ownerCrewId,
            out uint itemId,
            out string error);
        bool DespawnItem(uint itemId, out string error);
        bool SetItemOwner(uint itemId, Guid ownerPlayerId, Guid ownerCrewId, byte accessMode, out string error);
    }

    public interface IVesselMutationService
    {
        bool RenameVessel(Guid actorPlayerId, Guid crewId, ushort boatIndex, string customName, bool bypassLeaderCheck, out string error);
        bool AssignVesselToCrew(ushort boatIndex, Guid targetCrewId, out string error);
        int SweepIdleStarterBoats();
        Dictionary<string, object> RunVesselAdminAction(Dictionary<string, object> request);
        bool SpawnVessel(
            int prefabIndex,
            int portIndex,
            Guid ownerCrewId,
            Guid ownerPlayerId,
            WorldVec3 requestedPos,
            WorldQuat requestedRot,
            out ushort boatIndex,
            out Guid vesselId,
            out string error);
        bool StoreVessel(Guid vesselId, string note, out string error);
        bool RestoreVessel(Guid vesselId, int portIndex, out string error);
        bool RecoverVessel(Guid vesselId, int portIndex, out string error);
    }

    public interface IWorldControlService
    {
        void SetPaused(bool paused);
        void SetTimeOfDay(float hours, int? gameDay = null);
        void SendNoticeToPlayer(uint targetNetId, ContractNoticeKind kind, string message);
        void BroadcastNotice(ContractNoticeKind kind, string message, uint bubbleId = 0u);
    }

    public interface IModerationService
    {
        void KickPeer(uint netId, string reason);
        void BanPlayer(Guid playerId, string reason);
        bool UnbanPlayer(string identifier, out string reply);
        bool SetWhitelisted(string identifier, bool whitelisted, out string reply);
        bool SetAdmin(string identifier, bool isAdmin, out string reply);
        string ExecuteAdminCommand(string commandLine);
    }

    public interface IServerModEndpointV4
    {
        void OnModPacket(PeerSnapshot sender, ushort messageId, byte[] payload, bool reliable);
    }

    public interface IModNetworkService
    {
        uint ComputeModId(string modGuid);
        void RegisterEndpoint(string modGuid, ushort schemaVersion, IServerModEndpointV4 handler);
        void SendToPeer(uint targetNetId, uint modId, ushort messageId, byte[] payload, bool reliable = true);
        void Broadcast(uint modId, ushort messageId, byte[] payload, bool reliable = true, uint bubbleId = 0u);
        void RegisterRpcHandler(string modGuid, ushort schemaVersion, ushort requestMessageId, Func<PeerSnapshot, byte[], byte[]> handler);
        void SendRpcRequest(uint targetNetId, uint modId, ushort messageId, byte[] requestPayload, Action<byte[]> onResponse, long timeoutMs = 5000L);
        bool HasCompatibleClient(uint peerNetId, uint modId, ushort minSchemaVersion = 1);
    }

    public interface IModStateService
    {
        bool TryGetGlobal(uint modId, ushort keyId, out byte[] value, out uint revision);
        bool TryGetVessel(Guid vesselId, uint modId, ushort keyId, out byte[] value, out uint revision);
        bool TryGetItem(uint itemId, uint modId, ushort keyId, out byte[] value, out uint revision);
        bool TryGetPlayer(Guid playerId, uint modId, ushort keyId, out byte[] value, out uint revision);
        bool TryGetScene(string sceneKey, uint modId, ushort keyId, out byte[] value, out uint revision);
        IReadOnlyList<ModStateKeySnapshot> EnumerateKeys(uint modId, ContractModStateScope? scope = null);
        bool SubmitTransaction(uint modId, IReadOnlyList<ModStateWriteOpSpec> ops, out uint[] newRevisions, out string error);

        bool TryWriteState(
            uint modId,
            ContractModStateScope scope,
            ushort keyId,
            Guid entityGuid,
            uint entityUInt,
            string sceneKey,
            byte[] value,
            ContractModVisibility visibility,
            ContractModWritePolicy writePolicy,
            bool persistent,
            bool delete,
            out uint newRevision);
    }

    /// <summary>
    /// Registers commands on the server thread. Primary names and aliases are case-insensitive
    /// and trimmed. The whole registration fails if any name belongs to another plugin;
    /// the same owner may update its names. Registration is unavailable once that owner stops.
    /// </summary>
    public interface ICommandRegistry
    {
        void RegisterCommand(
            string name,
            Func<string, string, string> execute,
            string usage = "",
            string description = "",
            params string[] aliases);
    }

    /// <summary>
    /// Registers panel extensions on the server thread. RPC action names are case-insensitive
    /// and trimmed; another owner's action cannot be replaced. The same owner may update its action.
    /// Status and RPC callbacks are not dispatched once their registration starts stopping.
    /// </summary>
    public interface IPanelExtensionContract
    {
        void RegisterStatusContributor(string sectionKey, Func<Dictionary<string, object>> buildSection);
        void RegisterRpcAction(string actionName, Func<Dictionary<string, object>, Dictionary<string, object>> handler);
    }

    /// <summary>
    /// Scoped to one plugin registration, not its GUID. Timers must be registered on the server
    /// thread and throw ObjectDisposedException once that registration begins stopping.
    /// EnqueueMainThread accepts worker-thread callbacks; it returns false if stopping or full.
    /// Work not yet dispatched is discarded on teardown, even if a replacement uses the same GUID.
    /// </summary>
    public interface ISchedulerContract
    {
        IDisposable RunAfter(long delayMs, Action callback);
        IDisposable RunEvery(long intervalMs, Action callback);
        IDisposable RunEvery(long intervalMs, Action<double> callbackWithDeltaSeconds);
        bool EnqueueMainThread(Action callback);
    }

    public interface IPluginStorageService
    {
        string GetDataDirectory();
        bool TryReadSidecar(string key, out byte[] payload);
        void WriteSidecar(string key, byte[] payload);
        Dictionary<string, object> LoadJsonConfig(string fileName);
        void SaveJsonConfig(string fileName, Dictionary<string, object> data);
    }
}
