# 03. Client SDK, Entities, Coordinates, and Zero-DLL Bridge

[Architecture Overview](README.md) · [Protocol `223..228`](01-REGISTRATION-AND-WIRE-PROTOCOL.md) · [Authority & State Store](02-AUTHORITY-BUBBLES-AND-STATE-STORE.md)

This document details `namespace SailwindCoop.ModApi`, safe wrappers over Sailwind engine quirks (floating origin, dual `ShipItem` visual/physics transforms, `playerObserver` vs `playerController`), dynamic bubble links, `CoopBehaviour` frame scheduling, fault containment, and the zero-dependency single-file bridge `CoopModBridge.cs`.

---

## 1. Public `namespace SailwindCoop.ModApi` ([current version](VERSIONS.md))

The single-file source bridge can probe `HasOpenWorldScopes` separately from the reported ABI. Register once with `TryCreateSelfSynced(..., out bridge)` to keep the usual lifecycle/entity helpers and suppress only your mod's built-in adapter. A missing method or an unregistered GUID returns `WorldInactive`, not permission to write or to run a Solo fallback. These optional methods do not imply that atomic economy operations are available: check `HasWorldOperations`, and `HasWorldOperationRetry` before you offer to repeat one. See [paid actions](../MOD_API_GUIDE.md#paid-actions-and-lost-answers).

### 1.1. Entry Point (`CoopModApi`)
```csharp
namespace SailwindCoop.ModApi
{
    public enum SessionTopology : byte
    {
        Offline = 0,
        // 1 was Classic P2P. It stays unused.
        EmbeddedBubble = 2,
        Dedicated = 3,
    }

    public static class CoopModApi
    {
        public const int ApiVersion = 1;

        public static bool IsAvailable { get; }
        public static bool IsInSession { get; }
        public static SessionTopology Topology { get; }

        /// <summary>Registers a mod in the networking runtime and returns its handle.</summary>
        public static ICoopModHandle RegisterMod(ModRegistrationSpec spec);

        /// <summary>Looks up a previously registered mod handle by ModGuid.</summary>
        public static bool TryGetModHandle(string modGuid, out ICoopModHandle handle);

        /// <summary>Fault-isolating guard for Harmony postfixes/prefixes and callbacks.</summary>
        public static void RunGuarded(ICoopModHandle mod, System.Action body);
    }
}
```

### 1.2. Mod Handle (`ICoopModHandle`) & Domain Services
```csharp
namespace SailwindCoop.ModApi
{
    public interface ICoopModHandle
    {
        string ModGuid { get; }
        uint ModId { get; }
        ushort SchemaVersion { get; }

        IModAuthorityView Authority { get; }
        IModNetChannel Net { get; }
        IModStateClient State { get; }
        IModEntityService Entities { get; }
        IModCoordService Coords { get; }
        IModBubbleService Bubbles { get; }
        IModStreamService Streams { get; }

        /// <summary>Fires after JoinBootstrap + ModStateBaseline(WorldJoin) populate StateCache.</summary>
        event System.Action<ModSessionStartedContext> SessionStarted;
        event System.Action<ModSessionEndedContext> SessionEnded;

        /// <summary>Local client acquired simulation of a vessel (WorldJoin, VesselHandover, or Failover).</summary>
        event System.Action<VesselSimAcquiredContext> VesselSimulationAcquired;
        event System.Action<VesselSimReleasedContext> VesselSimulationReleased;

        /// <summary>Another vessel entered the 2400 m prewarm ring with its state baseline loaded.</summary>
        event System.Action<VesselPrewarmContext> VesselPrewarmed;

        /// <summary>Runs inside CoopBehaviour.Update at the [active *Compat] step after core sync ticks.</summary>
        event System.Action<float> NetworkTick;
        event System.Action<float> NetworkLateTick;

        /// <summary>True when at least one remote peer (or server endpoint) matches (ModGuid, SchemaVersion).</summary>
        bool HasActiveRemotePeer { get; }
        bool IsPeerCompatible(uint peerNetId);
    }
}
```

### 1.3. Payload Serialization & Messaging (`IModNetChannel`)
Mods do not need to reference `LiteNetLib` directly — the SDK provides pooled writers and bounded readers:

```csharp
public sealed class ModPayloadWriter : System.IDisposable
{
    public ModPayloadWriter(int initialCapacity = 128);
    public int Length { get; }
    public void WriteByte(byte value);
    public void WriteBool(bool value);
    public void WriteUShort(ushort value);
    public void WriteInt(int value);
    public void WriteUInt(uint value);
    public void WriteLong(long value);
    public void WriteFiniteFloat(float value, float fallback = 0f); // Clamps NaN/Infinity
    public void WriteVector3(UnityEngine.Vector3 value);
    public void WriteQuaternion(UnityEngine.Quaternion value);
    public void WriteGuid(System.Guid value);
    public void WriteBoundedString(string value, int maxChars = 256);
    public void WriteBytes(byte[] data, int offset, int count);
    public void WriteRawBytes(byte[] data, int offset = 0, int count = -1);
    public byte[] ToArray();
    public void Dispose();
}

public sealed class ModPayloadReader
{
    public int RemainingBytes { get; }
    public byte ReadByte();
    public bool ReadBool();
    public ushort ReadUShort();
    public int ReadInt();
    public uint ReadUInt();
    public long ReadLong();
    public float ReadFiniteFloat(float min = float.NegativeInfinity, float max = float.PositiveInfinity, float fallback = 0f);
    public UnityEngine.Vector3 ReadVector3();
    public UnityEngine.Quaternion ReadQuaternion();
    public System.Guid ReadGuid();
    public string ReadBoundedString(int maxChars = 256);
    public byte[] ReadBytes(int maxBytes);
    public byte[] ReadRemainingBytes();
}

public interface IModNetChannel
{
    void RegisterReliableHandler(ushort messageId, System.Action<ModPacketContext, ModPayloadReader> handler);
    void RegisterUnreliableHandler(ushort messageId, System.Action<ModPacketContext, ModPayloadReader> handler);

    void SendToWorldServer(ushort messageId, System.Action<ModPayloadWriter> write);
    void SendToBubbleLeader(ushort messageId, System.Action<ModPayloadWriter> write, bool reliable = true);
    void BroadcastToBubbleMembers(ushort messageId, System.Action<ModPayloadWriter> write, bool reliable = true, bool includeSelf = false);
    void BroadcastToSessionPeers(ushort messageId, System.Action<ModPayloadWriter> write, bool reliable = true, bool includeSelf = false);
    void BroadcastToBoatSimulators(ushort boatIndex, ushort messageId, System.Action<ModPayloadWriter> write, bool reliable = true);
    void SendToPlayer(uint targetNetId, ushort messageId, System.Action<ModPayloadWriter> write, bool reliable = true);
    void BroadcastNearbyUnreliable(ushort messageId, float maxRangeMeters, System.Action<ModPayloadWriter> write);
}
```

### 1.4. Replicated Cache & WAL Transactions (`IModStateClient`)
```csharp
public sealed class ModStateTransactionBuilder
{
    public ModStateTransactionBuilder PutGlobal(ushort keyId, byte[] value, ModWritePolicy policy = ModWritePolicy.AnyAuthenticatedPeer, uint? expectedRevision = null);
    public ModStateTransactionBuilder PutGlobal(ushort keyId, byte[] value, ModVisibility vis, ModWritePolicy policy = ModWritePolicy.AnyAuthenticatedPeer, uint? expectedRevision = null);
    public ModStateTransactionBuilder PutVessel(ushort boatIndex, ushort keyId, byte[] value, ModVisibility vis = ModVisibility.Public, uint? expectedRevision = null);
    public ModStateTransactionBuilder PutItem(uint itemId, ushort keyId, byte[] value, ModVisibility vis = ModVisibility.Public, uint? expectedRevision = null);
    public ModStateTransactionBuilder PutPlayer(System.Guid playerId, ushort keyId, byte[] value, ModVisibility vis = ModVisibility.Public, uint? expectedRevision = null);
    public ModStateTransactionBuilder PutScene(string sceneKey, ushort keyId, byte[] value, uint? expectedRevision = null);
    public ModStateTransactionBuilder PutScene(string sceneKey, ushort keyId, byte[] value, ModVisibility vis, uint? expectedRevision = null);
    public ModStateTransactionBuilder PutCas(ModStateScope scope, ushort keyId, byte[] value, uint expectedRevision, ushort boatIndex = 0, uint itemId = 0, System.Guid playerId = default, string sceneKey = "", ModVisibility vis = ModVisibility.Public);
    public ModStateTransactionBuilder Delete(ModStateScope scope, ushort keyId, ushort boatIndex = 0, uint itemId = 0, System.Guid playerId = default, string sceneKey = "", uint? expectedRevision = null);
}

public interface IModStateClient
{
    bool TryGetGlobal(ushort keyId, out byte[] value, out uint revision);
    bool TryGetVessel(ushort boatIndex, ushort keyId, out byte[] value, out uint revision);
    bool TryGetItem(uint itemId, ushort keyId, out byte[] value, out uint revision);
    bool TryGetPlayer(System.Guid playerId, ushort keyId, out byte[] value, out uint revision);
    bool TryGetScene(string sceneKey, ushort keyId, out byte[] value, out uint revision);

    /// <summary>Fast state upsert (UpsertImmediate, no OperationReceipt) — used for
    /// periodic state sync by the owning BubbleLeader or player.</summary>
    void SetVesselState(ushort boatIndex, ushort keyId, byte[] value, ModVisibility vis = ModVisibility.Public);
    void SetItemState(uint itemId, ushort keyId, byte[] value, ModVisibility vis = ModVisibility.Public);
    void SetPlayerState(System.Guid playerId, ushort keyId, byte[] value, ModVisibility vis = ModVisibility.OwnerOnly);

    /// <summary>Atomic WAL transaction (WalOpKind = 18) with idempotent ClientRequestGuid
    /// and OperationReceiptStatus callback.</summary>
    System.Guid SubmitTransaction(
        System.Action<ModStateTransactionBuilder> build,
        System.Action<ModTransactionResult> onReceipt = null);

    event System.Action<ModStateChangeEvent> StateChanged;
}
```

---

## 2. Solving Sailwind Engine Pitfalls

Common multiplayer bugs in Sailwind come from four engine quirks. The SDK wraps all four safely:

### 2.1. Floating Origin (`IModCoordService`) & `NetTransform`
`FloatingOriginManager` continuously shifts the local Unity scene around the player: two crews see different raw `transform.position` coordinates for the same patch of ocean.
- **`ToReal(Vector3 localPos)` / `ToLocal(Vector3 realPos)`:** wrap [CoordSpace.cs](../../Sync/Core/CoordSpace.cs) (`LocalToReal` / `RealToLocal`), also exposing `IsShiftingThisFrame`.
- **`ToBoatLocal(ushort boatIndex, Vector3 worldPos, Quaternion worldRot)` / `TryToBoatWorld(BoatLocalPose pose, out Vector3 worldPos, out Quaternion worldRot)`:** transform coordinates into the hull's physics body (`Rigidbody` parent in Sailwind 0.39+/1.0, immune to origin shifts and wave bobbing).
- **`CreateInterpolator(ModTransformSpace space, float bufferSeconds = 0.10f)`:** wraps [NetTransform.cs](../../Sync/Core/NetTransform.cs) and `NetClock` — giving mod companions, pets, or grappling hooks buffered `100 ms` interpolation and bounded extrapolation without hand-rolled `Vector3.Lerp`.

The source bridge adds `TryToBoatLocal(ushort slot, Vector3 pos, Quaternion rot, out Vector3 localPos, out Quaternion localRot)` using the existing ABI 1 body lookup. The older void helper echoes its inputs if the frame is missing. Prefer the boolean helper and skip failed samples. On the typed API check for `BoatLocalPose.BoatIndex == ushort.MaxValue` before transmission.

Call `BindBoat(slot)` before sampling a boat-local interpolator. Sampling without a resolved frame returns false. Changing from one bound slot to another clears the buffer. Dispose the old interpolator on body replacement even if the slot stays the same. See [routing a deck action](AUTHOR-GUIDE.md#route-a-deck-action).

### Entity discovery

On a runtime with discovery, `handle.Entities` also implements this separate interface. The source bridge exposes player and item queries through `CoopModBridge.HasEntityDiscovery` and ship queries through `CoopModBridge.HasVesselDiscovery`.

```csharp
public interface IModEntityDiscovery
{
    uint[] GetBubblePeerNetIds();
    uint[] GetTrackedItemIds(int prefabIndex = 0);
    bool TryGetPlayerId(uint netId, out System.Guid playerId);
    ushort[] GetVesselBoatIndices(int prefabIndex = 0);
    bool TryGetVesselInfo(ushort boatIndex, out System.Guid vesselId, out int prefabIndex, out bool isClone);
    bool TryGetVesselBoatIndex(System.Guid vesselId, out ushort boatIndex);
}
```

Read from the main thread after catch-up. Arrays are sorted copies. The bubble list excludes the server and yourself, and includes peers without your mod. Player IDs come from the session directory, independent of avatar placement. Unknown IDs return `false` and `Guid.Empty`. Only live local item entries with matching save identities are eligible. Zero selects every prefab and a negative filter matches nothing. Solo, pending join and teardown return no results. See the [startup example](../MOD_API_GUIDE.md#discovering-existing-players-and-items).

Ship discovery requires a positive hull template in a server manifest. A state delta alone cannot identify a ship. A failed reverse lookup returns `ushort.MaxValue`. Use the reported clone flag even for old worlds where clone slots can overlap the range now used by native hulls. See [purchased copies](../MOD_API_GUIDE.md#recognizing-purchased-copies).

### Local vessel body events

Use `handle as IModVesselBodyEvents`. The subscription belongs to the calling mod and uses its callback error handling.

```csharp
public interface IModVesselBodyEvents
{
    IDisposable WatchVesselBodies(Action<ushort, Guid, int, bool, Transform> onAttached,
        Action<ushort, Guid> onDetached = null, int prefabIndex = 0);
}
```

Attach receives slot, vessel GUID, template index, clone flag and body. Detach receives the previous slot and GUID. Call on the Unity thread and retain the returned subscription. Dispose it when your plugin unloads. A missing attach callback or negative template returns null. Zero covers all templates.

The first snapshot includes active local bodies with a manifest. Multiple embark frames of one hull produce one binding. Changes are sampled on the Mod API tick after directory or boat set changes and otherwise about twice a second. Short transitions between samples can coalesce. Release old bindings before processing replacements. Session end releases all bindings before `SessionEnded` and keeps subscriptions for the next join. Disposal releases the remaining bindings and stops further notifications. Neither event implies a change of ownership or a persistent deletion.

### 2.2. Dual `ShipItem` Transform & Prefab Registration (`IModEntityService`)
Every Sailwind `ShipItem` pairs a visual `ShipItem.transform` (under `currentActualBoat`) with a physics proxy `ItemRigidbody.transform` (under `currentWalkCol`). Moving only the visual transform is overwritten by physics on the very next frame.

```csharp
public interface IModEntityService
{
    bool TryGetBoatIndex(UnityEngine.Transform boatOrChild, out ushort boatIndex);
    bool TryGetVesselId(ushort boatIndex, out System.Guid vesselId);
    bool TryGetBoatBody(ushort boatIndex, out UnityEngine.Transform boatBody);
    UnityEngine.Vector3 GetAuthoritativeBoatVelocity(ushort boatIndex);

    bool TryGetItemId(UnityEngine.Component shipItemOrSaveable, out uint itemId);
    bool TryGetItem(uint itemId, out UnityEngine.GameObject itemObject);
    ushort GetItemSupportBoat(uint itemId); // ushort.MaxValue when on shore or held

    /// <summary>Moves both ShipItem visual and ItemRigidbody proxy safely via ItemSync helpers.</summary>
    bool TrySetItemPoseSafe(uint itemId, UnityEngine.Vector3 worldPos, UnityEngine.Quaternion worldRot, bool kinematic = false);

    bool TryGetPlayer(uint netId, out ModPlayerInfo info);
    UnityEngine.Transform GetLocalPlayerRenderBody(); // Always playerObserver, never playerController!
    UnityEngine.Transform GetLocalBoat();
    UnityEngine.Camera PickRenderCamera();
    uint[] GetSessionPeerNetIds();

    /// <summary>Appends custom prefabs to SharedPrefabRegistry before world snapshot and
    /// automatically updates ModRegistrationSpec.PrefabFingerprint.</summary>
    void RegisterCustomPrefabs(ICoopModHandle mod, System.Collections.Generic.IEnumerable<UnityEngine.GameObject> prefabs);
}
```
> **`playerObserver` & render layers:** `GetLocalPlayerRenderBody()` always returns `PlayerEmbarkerNew.playerObserver`, and `TryGetPlayer` returns the remote avatar root and render layer/culling info, avoiding the `~250`-unit offset of `playerController` and first-person camera culling masks.

### 2.3. Dynamic Cluster Links (`IModBubbleService`)
For grappling hooks, ship-to-ship towing, or lowered dinghies, [BubbleClusterer.cs](../../WorldServer/Bubbles/BubbleClusterer.cs) supports dynamic `HardDependencyEdge` links without exposing clusterer internals to mods:

```csharp
public interface IModBubbleService
{
    /// <summary>Prevents BubbleSplit between boatIndexA and boatIndexB beyond 1350 m until
    /// Dispose() or server TTL expiration on client disconnect/crash.</summary>
    ModBubbleLinkLease AcquireVesselLink(ushort boatIndexA, ushort boatIndexB, string reason, float ttlSeconds = 15f);
}
```
`ModApiRuntime` submits and renews active leases (`ModBubbleControlSubType.VesselLinkLease`) on `WorldServerHost`, cleaning up expired or disconnected leases automatically.

---

## 3. `CoopBehaviour` Tick Order & Fault Containment

### 3.1. Exact Frame Order in [CoopBehaviour.cs](../../Runtime/CoopBehaviour.cs)
1. **`Net.PollEvents()` / `EmbeddedHost.TickRealtime()` / `Dedicated.PollAndTick()`:** incoming `ModPacketReliable`, `ModPacketUnreliable`, `ModStateDelta`, `ModStateBaseline`, and `ModStreamChunk` messages buffer queued callbacks cleanly off the network decode path.
2. **Inside `BuildSteps()` at `[active *Compat]`** (runs every frame; after `Boats`, `Env`, `Players`, `Items`, and built-in compat ticks finish):
   - `SyncStep("ModApi.Tick", () => ModApiRuntime.Tick(_dt))`:
     - drains queued `SessionStarted`, inbound packets, `StateChanged`, `VesselPrewarmed`, `VesselSimulationAcquired`, and `VesselSimulationReleased`;
     - then invokes `NetworkTick(_dt)`.
   - By this point, all vessels, remote player avatars, items, and `ItemRigidbody` proxies match the current frame pose.
3. **Inside `LateUpdate()`** ([AvatarSnapshotSender.cs](../../Runtime/AvatarSnapshotSender.cs)):
   - While `IsMultiplayerConnected && !ClientAwaitingWorldSync`, `ModApiRuntime.LateTick(Time.deltaTime)` runs right after `AvatarSnapshotSender` updates head/IK mirroring (ideal for VR/camera/head attachments); unlike `ModApiRuntime.Tick`, it is skipped offline or while initial world sync is pending.

### 3.2. `ModFaultTracker` Circuit Breaker
Every mod callback, `NetworkTick`, `NetworkLateTick`, and `CoopModApi.RunGuarded` body executes inside exception isolation (logging the first 5 warnings and then every 25th). If a mod raises **`> 50` unhandled exceptions within `5 s`**, the circuit breaker sets `ModFaultTracker.IsTripped = true` for the remainder of the session and stops invoking it in `ModApiRuntime.Tick` without destabilizing `SailwindCoop` or other mods.

---

## 4. Zero-Dependency Bridge (`Tools/ModApiSdk/CoopModBridge.cs`)

Many modders prefer zero compile-time coupling so their mod stays optional for single-player users without referencing `SailwindCoop.dll`.

**[`Tools/ModApiSdk/CoopModBridge.cs`](../../Tools/ModApiSdk/CoopModBridge.cs)** is a self-contained drop-in `.cs` file compatible with **C# 5.0+ / `net46`**:
- Uses **only BCL and `UnityEngine` types** (`byte`, `uint`, `ushort`, `Guid`, `byte[]`, `Vector3`, `Quaternion`, `GameObject`, `Component`).
- Binds once on construction against `SailwindCoop.ModApi.CoopModApiBridgeEntry` ([bridge versions](VERSIONS.md)) via `Delegate.CreateDelegate`.
- In single-player without `SailwindCoop.dll`, `IsCoopLoaded == false`, `IsInSession == false`, `SimulatesBoat == true`, `CanControlItem == true`, packet sends act as safe no-ops, and `SetState`/`TryGetState`/`SubmitSingleCas` fall back to an in-memory cache.
- Executes per-frame calls via cached delegates with **zero per-tick reflection allocations**.
