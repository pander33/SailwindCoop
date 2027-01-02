# 01. Mod Registration & Wire Protocol (`MsgType 223..228`)

[Architecture Overview](README.md) · [Authority & State Store](02-AUTHORITY-BUBBLES-AND-STATE-STORE.md) · [Client SDK](03-ENTITIES-COORDINATES-AND-CLIENT-SDK.md)

This document defines the third-party mod registration lifecycle in `SailwindCoop.ModApi`, validation during `HelloExt` (`200`) / `HelloExtAck` (`201`), compact 6-byte addressing, and exact binary wire layouts for `MsgType 223..228`.

---

## 1. Mod Registration (ModRegistrationSpec)

**Upcoming item-catalog admission (main branch, protocol 163).** The base authenticated login also compares required saved-item catalogs. The item registry uses explicitly registered ownership when available; otherwise the client can identify item components and observed native directory registrations from loaded mods. Required owners and their concrete item catalogs must be compatible. Declaring a mod registration or one matching plugin version is not a substitute for matching the saved item IDs and content. Register content before joining, and keep a stable mapping. A changing item catalog may require reconnecting. This admission check does not change the public Mod API, bridge or Server Contracts versions. Refer to [SDK versions](VERSIONS.md) and [Mod Compatibility](../../MOD_COMPATIBILITY.md) for the corresponding public scope.

For independently synchronized mods, register `ModRegistrationSpec.SynchronizesItself = true` (source bridge: `TryCreateSelfSynced`) before joining. This selects the mod's synchronization instead of its built-in adapter. It does not make the mod mandatory or bypass schema/configuration checks. `GetWorldStatus` describes the server's Optional, Required or Inactive policy; it is not proof of completed admission. See the [open-world sample](../../Tools/ModApiSamples/OpenWorldSample/README.md).

Third-party BepInEx mods register during `Awake()` or `Start()` via `CoopModApi.RegisterMod(spec)` (or via the single-file bridge `CoopModBridge`).

```csharp
namespace SailwindCoop.Net
{
    public enum ModRequirementPolicy : byte
    {
        /// <summary>Peers without this mod can join; packets and deltas route only
        /// to clients declaring matching (ModGuid, SchemaVersion).</summary>
        ClientOptional = 0,

        /// <summary>Required on all peers in the active session cohort with matching
        /// SchemaVersion, ConfigFingerprint, and PrefabFingerprint.</summary>
        SessionSymmetric = 1,

        /// <summary>World-critical mod (custom regions, hulls, SaveablePrefabs).
        /// Pinned in the world's SMC3 compat sidecar and enforced after restarts.</summary>
        WorldCritical = 2,
    }
}

namespace SailwindCoop.ModApi
{
    public sealed class ModRegistrationSpec
    {
        public string ModGuid { get; set; } = "";
        public string DisplayName { get; set; } = "";
        public string ModVersion { get; set; } = "";
        public ushort SchemaVersion { get; set; } = 1;
        public SailwindCoop.Net.ModRequirementPolicy Requirement { get; set; } = SailwindCoop.Net.ModRequirementPolicy.SessionSymmetric;
        public uint ConfigFingerprint { get; set; }
        public uint PrefabFingerprint { get; set; }
        public uint Flags { get; set; } // Reserved feature/lifecycle flags
    }
}
```

### Registration Validation Rules
1. **`ModGuid`:** strictly ASCII `[a-zA-Z0-9._-]`, length `3..96` chars. The `com.sailwind.coop` prefix is reserved for `SailwindCoop` core and built-in adapters. Re-registering the same `ModGuid` is idempotent only if `SchemaVersion` matches; otherwise it throws `InvalidOperationException`.
2. **`DisplayName` & `ModVersion`:** max `64` and `32` chars respectively; sanitized via `ModIdHasher.SanitizeToken` (strips control characters and Unicode separators) before hitting the wire.
3. **`SchemaVersion >= 1`:** `0` is invalid. Bump whenever your wire payload format or `ModStateStore` value layout changes incompatibly.
4. **`ConfigFingerprint`:** optional `Crc32` over simulation-critical `ConfigEntry` settings. Mismatches on `SessionSymmetric`/`WorldCritical` reject with a readable mod label.
5. **Late registration:** once a session is active (`ModApiRuntime.IsInSession`), only `ClientOptional` registrations are allowed; `SessionSymmetric` and `WorldCritical` mods must register before joining a session.
6. **Per-peer limit:** up to `64` client `ModApi` entries (`HelloExtMsg.MaxClientModApis`), alongside the `128`-entry cap on `Capabilities`.

---

## 2. Compact Wire Addressing: `(uint ModId, ushort MessageId)`

Sending full string `ModGuid` headers on every 20 Hz packet would waste `~30–60` bytes per message. Registration computes a deterministic 32-bit identifier:

```csharp
uint modId = Crc32.Compute(Encoding.UTF8.GetBytes(modGuid.Trim().ToLowerInvariant()));
```

- `ModId == 0` is forbidden (if `Crc32` evaluates to `0`, bit `1u` is forced; `ModIdHasher.SystemPeerDirectoryModId = ModIdHasher.ComputeModId("com.sailwind.coop.modapi.peers")` is reserved for system peer directory entries).
- `ModGuid` travels over the wire **only at handshake time**. Runtime messages carry just **6 bytes of addressing**: `uint ModId` + `ushort MessageId` (`0..65535` per mod).
- **Handshake collision guard:** `ServerModCompatCoordinator` verifies `ModId == ComputeModId(NormalizeGuid(ModGuid))` and checks `ModId -> ModGuid` uniqueness; collisions reject with `RejectReason.ModVersionMismatch` naming the conflicting mod.

---

## 3. Handshake Integration & World Pinning (`SMC3`)

To avoid consuming bits in the 64-bit `ModFeatures` enum (which remains reserved for built-in `Sync/Compat` adapters), the handshake carries an independent `ModRegistrationRecord[]` list:

### `ModRegistrationRecord` Wire Format
- `string ModGuid` (max `96` chars)
- `string DisplayName` (max `64` chars)
- `string ModVersion` (max `32` chars)
- `uint ModId`
- `ushort SchemaVersion`
- `byte Requirement` (`ModRequirementPolicy`)
- `uint ConfigFingerprint`
- `uint PrefabFingerprint`
- `uint Flags`

### Handshake Rules & Compatibility Invariants
1. **Dedicated / Embedded (`HelloExtMsg` `200` / `HelloExtAckMsg` `201`, `Protocol.Version: see VERSIONS.md`):**
   - Mode 1 `HelloExtMsg` includes `ModRegistrationRecord[] ClientModApis` (up to `64` entries).
   - `ServerModCompatCoordinator.EvaluateClientModApis` verifies:
     - valid GUIDs, derived `ModId`, and zero `ModId` hash collisions;
     - satisfaction of `RequiredModGuids` from `server.config.json`;
     - match against all `WorldCritical` mods pinned in `WorldDatabase.Sidecars["compat:pinned_caps"]` (`SMC3` magic `0x534D4333u`, backwards-compatible with legacy `SMC2` `0x534D4332u` records while preserving unset `_hasPinnedModApis`);
     - on first join, `WorldCritical` mods are pinned permanently into `SMC3` (and when `PinFirstClientMods = true`, `SessionSymmetric` mods are pinned too); joining clients cannot introduce a *new* `WorldCritical` mod once the world is pinned without it;
     - mismatches on `SessionSymmetric` or `WorldCritical` (`Missing`, `Requirement`, `SchemaVersion`, `ConfigFingerprint`, or `PrefabFingerprint`) reject cleanly with `RejectReason.ModVersionMismatch` formatted as `DisplayName (ModGuid vX, schema Y)` — with zero mod file transfers.
   - `HelloExtAckMsg` returns `NegotiatedModApiEntry[] EffectiveModApis` (`uint ModId`, `ushort SchemaVersion`, `byte Requirement`, `uint NegotiatedFlags`) so clients immediately know active session endpoints (including `.NET 10` `IServerModEndpoint` support via flag bit `1u`).
2. **Optional mods of other players:** availability of `ClientOptional` peers is propagated via internal `ModStateBaseline`/`ModStateDelta` entries on `ModStateStore.SystemPeerDirectoryModId`, powering `ICoopModHandle.HasActiveRemotePeer` and `IsPeerCompatible(netId)`.

**Dedicated inventory pins are separate from ModApi registration pins.** For a new inventory pinned with `PinFirstClientMods`, the server skips HelmVR (`com.skeptic043.sailwind.helmvr`) and known client-optional releases Sailwind Herald Chat `0.1.0` and New Year Fireworks `1.0.0`. This exception does not apply when the operator explicitly requires the mod in `RequiredModGuids` or the mod registers a shared policy. An arbitrary `ClientOptional` declaration cannot disable inventory pinning. Existing inventory pins are enforced as saved; this change does not migrate an existing world.

---

## 4. `MsgType 223..228` Allocation & LiteNetLib Channels

In [Net/Messages/Messages.cs](../../Net/Messages/Messages.cs), slots `173..199` remain reserved and slot `250` must stay unknown (`Tools/ProtocolSmoke/Program.cs`). All third-party mod communication shares six message IDs (`223..228`):

| `MsgType` | ID | `MessageDirection` | `AcceptOnWorldServer` | Channel & `DeliveryMethod` | Purpose |
|---|---:|---|---|---|---|
| `ModPacketReliable` | `223` | `MsgFlow.Both` | Always when handshaked; `ToBubbleMembers` / `ToBoatSimulators` enforce bubble leader/membership in `ModApiRouter` | `InteractiveChannel (0)`, `ReliableOrdered` | Discrete commands, RPCs, reliable state signals |
| `ModPacketUnreliable` | `224` | `MsgFlow.Both` | Same; never upgraded to `ReliableOrdered`; `ToNearbyPeers` allowed here only | `InteractiveChannel (0)`, `Unreliable` | Continuous poses, animations, FX & proximity triggers (`<= 900 B`) |
| `ModStateWrite` | `225` | `MsgFlow.ToHost` | Authenticated playing session + `ModWritePolicy` checks | `InteractiveChannel (0)`, `ReliableOrdered` | State upsert/delete/CAS WAL transaction (+ `WalOpKind 18`) |
| `ModStateDelta` | `226` | `MsgFlow.ToClient` | Server / host -> client only | `InteractiveChannel (0)` (`WaitingCatchUpAck`) / `BulkStateChannel (2)` (`Playing`), `ReliableOrdered` | Live replicated key deltas with monotonic `Revision` |
| `ModStateBaseline` | `227` | `MsgFlow.ToClient` | Server / host -> client only | `InteractiveChannel (0)` (Dedicated/Embedded `WorldJoin` & live transitions), `ReliableOrdered` | Batched snapshot for join, `BubblePrewarm`, `VesselHandover`, `Failover`, resync |
| `ModStreamChunk` | `228` | `MsgFlow.Both` | Handshaked; pre-inspect + rate-limited on `Channel 3` | `FileTransferChannel (3)`, `ReliableOrdered` | Signature-verified non-executable media blobs up to `1 MiB` |

> **`InteractiveChannel (0)` Protection:** Just like `VoiceData` (`160`) and `RadioAudio` (`169`), `ChannelForSend` never upgrades `ModPacketUnreliable` (`224`) to `ReliableOrdered`. Payloads `> 900 B` are dropped at send/deserialize time to avoid head-of-line blocking on channel `0`.

> **`ModStateDelta` (`226`) vs `ModStateBaseline` (`227`) Ordering:** Client cache ignores entries with `incoming.Revision <= existing.Revision`. In `WorldServer`, Dedicated/Embedded `WorldJoin` baselines, `WaitingCatchUpAck` deltas (including `PeerDirectoryDelta`), and live transition baselines (`BubblePrewarm`, `VesselHandover`, `Failover`, `ManualResync`) all travel on `InteractiveChannel (0)` alongside `BubbleAssign`/`BubblePrewarm`, while `DedicatedClientSession.TryCompleteCatchUp()` replays `WorldJoin` baselines strictly before any queued deltas.

---

## 5. Exact Wire Layouts (`223..228`)

Strings and byte arrays use bounded `BubbleWire` helpers (`MaxSmallStringChars`, `ReadCheckedCount`, `ReadBytesInt`) and `Protocol.ReadBody` verifies `r.AvailableBytes == 0`.

### `223` — `ModPacketReliableMsg`
```text
[byte   RoutingTarget]       // ToWorldServer=0, ToBubbleLeader=1, ToBubbleMembers=2,
                             // ToAllSessionPeers=3, ToSpecificPlayer=4, ToBoatSimulators=5
[byte   Flags]               // Bit0=IncludeSelf, Bit1=RequireSchemaMatch (default 1)
[uint   ModId]               // ComputeModId(modGuid)
[ushort MessageId]           // Mod-local message ID
[uint   PeerNetId]           // Inbound: TargetNetId (for ToSpecificPlayer=4);
                             // Outbound: server-stamped TRUE SenderNetId (anti-spoof)
[ushort ScopeRef]            // BoatIndex for ToBoatSimulators=5
[uint   BubbleEpoch]         // Optional expected BubbleEpoch (0 = skip check)
[ushort PayloadLen]          // 0 .. 16384 (MaxPayloadBytes = 16384)
[byte[] Payload]             // Raw mod bytes
```

### `224` — `ModPacketUnreliableMsg`
```text
[byte   RoutingTarget]       // ToWorldServer=0 .. ToBoatSimulators=5, ToNearbyPeers=6
[byte   Flags]               // Bit0=HasProximityRange, Bit1=IncludeSelf, Bit2=RequireSchemaMatch
[uint   ModId]
[ushort MessageId]
[uint   PeerNetId]           // Overwritten by router with true SenderNetId
[uint   ServerTick]          // Sender/interp clock tick
[ushort BoatOrRangeRef]      // BoatIndex for ToBoatSimulators=5
[ushort ProximityMeters]     // Present if FlagHasProximityRange set: 1 .. 4000 m
[ushort PayloadLen]          // 0 .. 900 (MaxPayloadBytes = 900)
[byte[] Payload]
```

### `225` — `ModStateWriteMsg`
Carries either immediate leader state updates or multi-op atomic WAL CAS transactions (`1..16` operations).

```text
[Guid   ClientRequestGuid]   // Idempotency key for ReceiptCache (Guid.Empty if fire-and-forget)
[byte   WriteMode]           // 0 = UpsertImmediate, 1 = DurableWalTransaction (WAL + OperationReceipt)
[uint   ModId]
[uint   BubbleEpoch]         // Verified for BubbleLeaderOnly / EntityOwnerOnly vessel/item writes
[ushort OpCount]             // 1 .. 16 (MaxOpsPerWrite = 16)
  Repeated OpCount times:
    [byte   Scope]           // Global=0, Vessel=1, Item=2, Player=3, Scene=4
    [byte   OpFlags]         // Bit0=Delete, Bit1=CheckExpectedRevision, Bit2=Persistent (default 1)
    [byte   Visibility]      // Public=0, OwnerOnly=1, BubbleOnly=2
    [byte   WritePolicy]     // BubbleLeaderOnly=0, EntityOwnerOnly=1, AnyAuthenticatedPeer=2,
                             // TransactionalCasOnly=3, ServerPluginOnly=4
    [ushort KeyId]           // Mod-defined key ID within scope
    [Guid   EntityGuid]      // VesselId or PlayerId (Guid.Empty falls back to EntityUInt boat index on server)
    [uint   EntityUInt]      // ItemId (Item) or BoatIndex (Vessel)
    [string EntitySceneKey]  // Sanitized single-line non-control token when Scope == Scene (<= 64 chars via ModIdHasher.SanitizeSceneKey); else ""
    [uint   ExpectedRevision]// Verified when CheckExpectedRevision flag set
    [int    ValueLen]        // 0 .. 8192 (MaxValueBytes = 8192)
    [byte[] Value]
```

### `226` — `ModStateDeltaMsg`
```text
[uint   ModId]
[uint   SourceNetId]         // Originating peer (0 = server)
[ushort EntryCount]          // 1 .. 32 (total estimated bytes <= 32768)
  Repeated EntryCount times:
    [byte   Scope]
    [byte   DeltaFlags]      // Bit0=Deleted, Bit1=FromServerPlugin, Bit2=Persistent
    [byte   Visibility]
    [byte   WritePolicy]
    [ushort KeyId]
    [Guid   EntityGuid]
    [uint   EntityUInt]
    [string EntitySceneKey]  // <= 64 chars
    [uint   Revision]        // Monotonic key revision
    [int    ValueLen]        // 0 .. 8192
    [byte[] Value]
```

### `227` — `ModStateBaselineMsg`
Sent in chunks (`<= 32 768 B` per batch), reassembled atomically by `BaselineId` until all `BatchCount` batches arrive before firing mod events.

```text
[byte   Reason]              // WorldJoin=0, BubblePrewarm=1, VesselHandover=2, Failover=3, ManualResync=4
[uint   BaselineId]
[uint   BatchIndex]          // 0 .. BatchCount - 1
[uint   BatchCount]          // >= 1
[double ElapsedGameHours]    // Simulated game hours elapsed while Parked (0 if not woken from Parked)
[double ElapsedRealSeconds]  // Wall-clock seconds elapsed while Parked
[ushort EntryCount]          // 0 .. 256 entries per batch (can be 0 for Wake/Failover timing delivery)
  Repeated EntryCount times:
    [uint   ModId]           // Prepended per entry (includeModId: true) so one baseline can carry multiple mods
    (followed by the same ModStateDeltaEntry fields as ModStateDeltaMsg, batch <= 32768 B)
```

### `228` — `ModStreamChunkMsg`
In-memory stream for non-executable user media (`PNG`, `JPEG`, `WebP`, `OggVorbis`, `Utf8Json`, `RawNonExec` up to `1 MiB`). Never permitted for `.dll` / `.exe` / `.zip` transfers.

```text
[uint   ModId]
[uint   StreamId]
[uint   PeerNetId]           // Outbound: TargetNetId (0 = bubble); Inbound: true SenderNetId
[byte   Stage]               // Begin=1, Data=2, End=3, Abort=4, CreditAck=5
[byte   MediaKind]           // Png=1, Jpeg=2, Webp=3, OggVorbis=4, Utf8Json=5, RawNonExec=6
[uint   TotalBytes]          // 1 .. 1048576 (1 MiB)
[ushort ChunkIndex]          // 0 .. 127 (Begin must be 0)
[int    HeaderSha256Len]   // Length prefix (32 on Begin, 0 otherwise) written by BubbleWire.PutBytesInt
[byte[] HeaderSha256]        // 32 bytes on Begin; omitted when HeaderSha256Len == 0
[int    DataLen]             // 0 .. 8192 (0 required on End/Abort/CreditAck)
[byte[] Data]
```

#### Mandatory Executable & Media Inspection (`ModStreamInspector`)
Both sender (`ModApiRuntime`), router (`ModApiRouter`, buffering up to `512 B` in `HeaderAccum` before forwarding), and receiver validate incoming streams:
- **Unconditionally rejected signatures** (even when split across chunks within the first `512 B`):
  - Windows PE (`MZ`), Linux ELF (`\x7FELF`), Mach-O (`CAFEBABE`, `FEEDFACE`, `FEEDFACF`, reversed), ZIP/BepInEx (`PK\x03\x04`, `PK\x05\x06`, `PK\x07\x08`), `Rar!`, `7z\xBC\xAF\x27\x1C`, `GZip`, `XZ`, `BZip2`, `Zstd`, Unix `!<arch>`, and TAR (`ustar` at offset `257`).
- **Format magic verification:** `Png` (`\x89PNG\r\n\x1A\n`), `Jpeg` (`\xFF\xD8\xFF`), `Webp` (`RIFF....WEBP`), `OggVorbis` (`OggS`), and incremental strict UTF-8 JSON validation (`Utf8Json`, properly spanning multi-byte runes across chunk boundaries and the `512 B` pre-inspect limit).
- Any failure, truncation, `End` SHA-256 mismatch, or rate-limit overflow immediately triggers `Abort` before unverified chunks are processed.
