using System;

namespace SailwindCoop.Server.Contracts
{
    public interface IServerEventBus
    {
        IDisposable Subscribe<TEvent>(Action<TEvent> handler, ContractEventPriority priority = ContractEventPriority.Normal);
    }

    public sealed class PeerAuthenticatingEvent
    {
        public uint SessionId;
        public Guid PlayerId;
        public string PlayerName = "";
        public string Endpoint = "";
        public string IdentityPubKeyHex = "";
        public bool IsAdmin;
        public PluginHookVerdict Verdict;
    }

    public sealed class PeerJoinedEvent
    {
        public PeerSnapshot Peer;
    }

    public sealed class PeerLeftEvent
    {
        public PeerSnapshot Peer;
        public string Reason = "";
    }

    public sealed class EconomyOpValidatingEvent
    {
        public ushort OpKind;
        public Guid PlayerId;
        public uint ActorNetId;
        public int PortId = -1;
        public long TotalCostOrDelta;
        public int CurrencyIndex;
        public uint TargetItemId;
        public ushort TargetBoatIndex;
        public PluginHookVerdict Verdict;
    }

    public sealed class EconomyOpCommittedEvent
    {
        public ulong OperationId;
        public long UtcMs;
        public ushort OpKind;
        public string OpKindName = "";
        public Guid PlayerId;
        public string PlayerName = "";
        public int PortId = -1;
        public long AmountOrDelta;
        public int CurrencyIndex;
        public int ItemCount;
        public ushort TargetBoatIndex;
        public string SourcePluginGuid = "";
    }

    public sealed class ItemOpValidatingEvent
    {
        public ushort OpKind;
        public Guid PlayerId;
        public uint ActorNetId;
        public uint ItemId;
        public Guid VesselId;
        public int PrefabIndex;
        public PluginHookVerdict Verdict;
    }

    public sealed class ModStateWriteValidatingEvent
    {
        public Guid PlayerId;
        public uint ActorNetId;
        public uint ModId;
        public bool IsDurableWal;
        public ContractModStateScope Scope;
        public ushort KeyId;
        public Guid EntityGuid;
        public uint EntityUInt;
        public string EntitySceneKey = "";
        public bool IsDelete;
        public int ValueBytes;
        public PluginHookVerdict Verdict;
    }

    public sealed class ModPacketRelayValidatingEvent
    {
        public uint SenderNetId;
        public Guid SenderPlayerId;
        public uint ModId;
        public ushort MessageId;
        public byte RoutingTarget;
        public bool Reliable;
        public int PayloadBytes;
        public PluginHookVerdict Verdict;
    }

    public sealed class PlayerCrewChangedEvent
    {
        public Guid PlayerId;
        public string PlayerName = "";
        public Guid PreviousCrewId;
        public string PreviousCrewName = "";
        public Guid NewCrewId;
        public string NewCrewName = "";
        public string Reason = "";
    }

    public sealed class VesselSpawnPlanningEvent
    {
        public int PortIndex;
        public int PrefabIndex;
        public bool IsStarterSpawn;
        public WorldVec3 Position;
        public WorldQuat Rotation = WorldQuat.Identity;
        public bool AnchorSet;
        public float AnchorLength;
        public bool NeedsInitialDockMooring;
        public bool Modified;
        public PluginHookVerdict Verdict;
    }

    public sealed class VesselLifecycleEvent
    {
        public string Kind = "";
        public Guid VesselId;
        public ushort BoatIndex;
        public int PrefabIndex;
        public Guid OwnerCrewId;
    }

    public sealed class WorldDayChangedEvent
    {
        public int PreviousDay;
        public int NewDay;
        public float TimeOfDay;
    }

    public sealed class WorldPausedChangedEvent
    {
        public bool IsPaused;
    }

    public sealed class CheckpointWrittenEvent
    {
        public long Generation;
        public ulong LastOperationId;
    }

    public sealed class VesselActionValidatingEvent
    {
        public string Action = "";
        public Guid PlayerId;
        public uint ActorNetId;
        public ushort BoatIndex;
        public Guid VesselId;
        public int PortIndex = -1;
        public int PrefabIndex;
        public PluginHookVerdict Verdict;
    }

    public sealed class CrewActionValidatingEvent
    {
        public byte ActionKind;
        public Guid PlayerId;
        public uint ActorNetId;
        public Guid TargetPlayerId;
        public Guid TargetCrewId;
        public string Argument = "";
        public PluginHookVerdict Verdict;
    }

    public sealed class SleepWarpValidatingEvent
    {
        public byte SleepingCount;
        public byte EligibleCount;
        public byte AfkCount;
        public bool IsTavernWarp;
        /// <summary>Stable v1 request kind: 4 at sea, 144 for a stationary time skip. Not the current adaptive rate.</summary>
        public float RequestedMultiplier;
        /// <summary>The adjustable rate ceiling, initially the configured sea maximum or 144 for a time skip.
        /// A plugin may lower it to limit the shared clock, or to 1 to suppress acceleration.</summary>
        public float MaxAllowedMultiplier;
        public PluginHookVerdict Verdict;
    }

    public sealed class BubbleTopologyChangedEvent
    {
        public int ActiveBubbleCount;
        public BubbleSnapshot[] Bubbles = Array.Empty<BubbleSnapshot>();
    }

    public sealed class ItemSpawnedEvent
    {
        public uint ItemId;
        public int PrefabIndex;
        public ContractItemPlacementKind Placement;
        public Guid VesselId;
        public Guid OwnerPlayerId;
        public Guid OwnerCrewId;
        public string SourcePluginGuid = "";
    }

    public sealed class ItemDespawnedEvent
    {
        public uint ItemId;
        public int PrefabIndex;
        public string Reason = "";
        public string SourcePluginGuid = "";
    }

    public sealed class ItemTransferredEvent
    {
        public uint ItemId;
        public Guid OldOwnerPlayerId;
        public Guid NewOwnerPlayerId;
        public Guid OldOwnerCrewId;
        public Guid NewOwnerCrewId;
        public string SourcePluginGuid = "";
    }

    public sealed class SleepWarpCompletedEvent
    {
        public int GameDay;
        public float TimeOfDay;
        public double ElapsedGameHours;
        public int SleepingPlayers;
    }
}
