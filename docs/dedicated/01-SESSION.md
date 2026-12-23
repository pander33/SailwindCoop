# 01. Sessions, the shared `WorldServer` daemon, routing, and the protocol

[Project map](README.md) · [World and bubbles](02-WORLD-AND-VESSELS.md) · [Economy and persistence](04-ECONOMY-AND-SAVE.md)

## Roles and the two ways to run the `WorldServer` core

In the removed Classic implementation, the host combined three roles that cannot scale together across the entire map: maintaining the persistent save and economy, routing network traffic, and simulating physics for every boat. The new architecture defines a separate contract for each role while keeping **a single client mod**:

| Context | Responsibilities | Where it runs |
|---|---|---|
| **`WorldServer`** (`NetId = 1`, no avatar) | Maintains the persistent world, the `VesselId`/`ItemId`/`PlayerId` registry, the write-ahead log (WAL), markets, missions, the shipyard, dice games, the world clock, the storm map, and bubble clustering. It never spawns a player in the world or joins voice chat. | **Mode A (`Host multi-ship world` / `PeerHost`):** embedded in the host process using `EmbeddedHostController` and `SteamLink`/UDP with the active `slot0..5.save`. Embedded Host is internal; Classic P2P is retired and its remaining code is being removed. **Mode B (`Dedicated`):** a standalone `SailwindCoop.Server` console process (`.NET 10`, `net10.0`, Windows/Linux/Docker, no GPU required). |
| **`BubbleLeader`** | The server assigns a `Sailwind.exe` client to simulate physics for an active bubble `(BubbleId, BubbleEpoch)`. It runs `PhysX`, GPU-based `Crest` simulation, and calculations for sail forces, anchors, mooring lines, and loose items within the bubble. It broadcasts `BoatState`/`ControlState` updates and sends periodic `BubbleCheckpoint` messages. | On the lead player's machine in each bubble. If a second crew sails to another archipelago on a separate boat, its bubble gets its own `BubbleLeader`. |
| **`BubbleMember`** | All other clients in the same `BubbleId`. | On each member's machine. Members keep hulls in the bubble kinematic (`BoatSync` + `NetTransform`), send control commands to the bubble, and use `CrestWaterSync` to synchronize water phases with the leader. |

The public client can join a Dedicated server on Sailwind 1.0.6. In-game Embedded Host and its Steam Relay are not available to players; Embedded steps below describe internal flows or design. The Dedicated server runs the shared **WorldServer** core on .NET 10 without referencing UnityEngine.

## Building the shared `Net/` layer without Unity

`RuntimeSmoke` checks that `Net/` does not reference `Assembly-CSharp` or `UnityEngine.Time`. These design choices let both `Net/` and `WorldServer/` compile directly into `SailwindCoop.csproj` (`net46`) and `Server/SailwindCoop.Server.csproj` (`net10.0` with `HEADLESS_SERVER` defined) without duplicating DTO classes:

1. Under `#if HEADLESS_SERVER`, [Net/Primitives/UnityMathShim.cs](../../Net/Primitives/UnityMathShim.cs) provides compatible implementations of `UnityEngine.Vector2`, `UnityEngine.Vector3`, `UnityEngine.Quaternion`, and `Mathf` with identical fields and methods. Messages continue to use `Vector3` / `Quaternion` without separate `NetVec3`/`NetQuat` wrappers.
2. `NetClock` uses only `Stopwatch` and does not depend on `UnityEngine.Time`. The main loop in `Server/Program.cs` (`RunInteractiveLoop`) calls `host.PollNetwork()` with a wait interval of `waitMs = 1..2 ms`. `_logicOffsetMs` in `WorldServerHost` provides a monotonic logical clock.
3. `NetDataWriter` / `NetDataReader` serialization in [Protocol.cs](../../Net/Protocol.cs) is byte-for-byte identical on both builds under `Protocol 143` (`3` floats per vector, `4` floats per quaternion). `ProtocolSmoke` verifies this.

## Protocol extensions: reserved P2P IDs and the `200..255` block

Exact message IDs are defined in [Messages.cs](../../Net/Messages/Messages.cs); active routing and edition-specific handling are tracked in [RoutingMatrix.csv](../../Tools/ProtocolSmoke/RoutingMatrix.csv) and [Protocol.cs](../../Net/Protocol.cs). The table below highlights selected families, not the complete inventory.

- **`173..199` (27 IDs):** reserved for classic P2P and built-in features (`173..182` allocated), except `198..199`, the key exchange of protocol 144. The `235..237` range is reserved for `SailwindHeraldChat`. ID `250` is deliberately left unassigned for `ProtocolSmoke`.
- **`200..222, 229..234, 238..249, 251..255`:** allocated to the shared `WorldServer` + `Bubble Authority` protocol (`Protocol 133..144`). IDs **`223..228`** are allocated to the public Mod Network API (`SailwindCoop.ModApi`, see [01-REGISTRATION-AND-WIRE-PROTOCOL.md](../mod-api/01-REGISTRATION-AND-WIRE-PROTOCOL.md)):

| `MsgType` | Message name | Channel and delivery | Direction and key fields (actual C# contract) |
|---|---|---|---|
| `198` | `SecureOffer` | `0`, ReliableOrdered | `WorldServer -> Client`, open: `byte[32] ServerPublicKey`, `byte[32] EphemeralPublicKey`, `string WorldId`, `byte[64] Signature`, `byte[32] Challenge` |
| `199` | `SecureStart` | `0`, ReliableOrdered | `Client -> WorldServer`, open: `byte[32] EphemeralPublicKey`. Everything after it is encrypted. |
| `200` | `HelloExt` | `0`, ReliableOrdered | `Client -> WorldServer` (two phases: `RequestedMode=0` requests a challenge, `RequestedMode=1` supplies the signature): `int ProtocolVersion`, `byte RequestedMode`, `string WorldId`, `string PlayerName`, `string Avatar`, `byte[] IdentityPubKey`, `byte[] AuthSignature`, `byte[] SteamTicketOpt` (carries `Passcode`), `string CachedTemplateSha256`, `ModCapabilityEntry[] Capabilities`, `string GameBuild`, `ModRegistrationRecord[] ClientModApis` |
| `201` | `HelloExtAck` | `0`, ReliableOrdered | `WorldServer -> Client`: `byte Mode` (`0=Challenge`, `1=AuthAck`), `string WorldId`, `ulong SessionId`, `uint AssignedNetId`, `Guid PlayerId`, `long ServerTick`, `byte[] ChallengeOrAck`, `string TemplateSha256`, `int TemplateRawBytes`, `uint ServerFlags` (`HelloExtServerFlags`: `AllowSteamFriendJoin=1`, `AllowSleepFastForward=2`, `ReadOnlyAccess=4`), `ulong EffectiveModFeatures`, `string PublicEndpoint`, `NegotiatedModApiEntry[] EffectiveModApis` |
| `202` | `TemplateRequest` | `3`, ReliableOrdered | `Client -> WorldServer`: `string TemplateSha256`, `int ResumeChunkIndex` (`-1` on a local cache hit starts `JoinBootstrap` immediately) |
| `203` | `TemplateChunk` | `3`, ReliableOrdered | `WorldServer -> Client`: `int ChunkIndex`, `byte[] Data` (paced by `Config.TemplateChunksPerTickPerClient` so downloads do not increase RTT for active bubbles) |
| `204` | `TemplateEnd` | `3`, ReliableOrdered | `WorldServer -> Client`: `bool Ok`, `string TemplateSha256`, `string Error` |
| `205..207` | `JoinBootstrapBegin / Chunk / End` | `2`, ReliableOrdered | `WorldServer -> Client`: gzip-compressed `"JBOT"` binary codec (`0x4A424F54`, [JoinBootstrapCodec.cs](../../WorldServer/Storage/JoinBootstrapCodec.cs)): `WorldId`, `SchemaVersion`, `BaselineTick`, `GameDay`, `TimeOfDay`, `DomainRevision`, `PlayerRecord`, `VesselRecord[]`, and `ItemRecord[]` relevant to the player or spawn point |
| `208` | `ClientBootstrapReady` | `0`, ReliableOrdered | `Client -> WorldServer`: `ulong SessionId`, `long AppliedBaselineTick`, `bool SceneLoadOk`, `string Error` |
| `209` | `SpawnGrant` | `0`, ReliableOrdered | `WorldServer -> Client`: `uint BubbleId`, `uint BubbleEpoch`, `uint LeaderNetId`, `byte SupportKind` (`0=Shore`, `1=Vessel`), `Guid VesselId`, `ushort BoatIndex`, `uint Generation`, `Vector3 PosePos`, `Quaternion PoseRot`, `uint[] CatchUpBarrierSeq` |
| `210` | `CatchUpBarrier` | `0/1/2`, ReliableOrdered | `WorldServer -> Client`: `uint SubscriptionId`, `byte ChannelIndex`, `uint Seq` (marks the end of the backlog of deltas and `ModStateBaseline` messages accumulated while Unity loaded) |
| `211` | `CatchUpAck` | `0`, ReliableOrdered | `Client -> WorldServer`: `uint SubscriptionId`, `uint LastSeq`. Only then does the client enable player input and enter `Stage = Playing`. |
| `212` | `BubbleAssign` | `0`, ReliableOrdered | `WorldServer -> Bubble`: `uint BubbleId`, `uint BubbleEpoch`, `uint LeaderNetId`, `BubbleAssignReason Reason` (`Spawn=0`, `Merge=1`, `Split=2`, `Failover=3`, `Park=4`, `MemberChange=5`), `uint[] MemberNetIds`, `ushort[] SimulatedBoatIndices`, `ushort[] SlavedBoatIndices` |
| `213` | `FarBoatState` | `2`, Unreliable | `Leader -> WorldServer -> FarRing` (2 Hz, `FarBoatIntervalSec = 0.5f`): `ushort BoatIndex`, `uint Generation`, `long Tick`, `Vector3 RealPos`, `Quaternion Rot`, `Vector3 RealVel`, `byte[] SailUnrollCompact` |
| `214` | `BubblePrewarm` | `0`, ReliableOrdered | `WorldServer -> PrewarmTargets`: `uint TargetLeaderNetId`, `int LeaderOriginStepsX`, `int LeaderOriginStepsZ`, `VesselManifestDto[] IncomingVessels`, `WaveCycleDto Cycle`, `float[] PhasesWindAndInertia` |
| `215` | `VesselHandoverFreeze` | `0`, ReliableOrdered | `WorldServer -> OldOwner`: `uint HandoverId`, `uint NewBubbleId`, `uint NewEpoch`, `uint NewLeaderNetId`, `ushort[] BoatIndices` |
| `216` | `VesselHandoverSnapshot` | `0`, ReliableOrdered | `OldOwner -> WorldServer -> NewLeader`: `uint HandoverId`, `uint NewEpoch`, `ushort BoatIndex`, `uint Generation`, `long Tick`, `Vector3 RealPos`, `Quaternion Rot`, `Vector3 LinearVel`, `Vector3 AngularVel`, `float[] RopeLengths`, `float RudderInput`, `bool WheelLocked`, `AnchorSnapshotDto Anchor`, `MooringLinkDto[] Moorings`, `BoatDamageDto Damage`, `DeckItemPoseDto[] LiveItems` |
| `217` | `VesselHandoverCommit` | `0`, ReliableOrdered | `NewLeader -> WorldServer -> Bubble`: `uint HandoverId`, `uint NewEpoch`, `ushort BoatIndex`, `long EngagedAtTick` |
| `218` | `BubbleCheckpoint` | `2`, ReliableOrdered | `BubbleLeader -> WorldServer` (every `1.5 s` and when mooring, anchoring, or stopping): `uint BubbleId`, `uint BubbleEpoch`, `long Tick`, `VesselCheckpointDto[]`, `SettledItemPoseDto[]` |
| `219` | `MarketQuery` | `1`, ReliableOrdered | `Client -> WorldServer`: `uint RequestId`, `int PortId`, `uint LastKnownPortRevision` |
| `220` | `MarketSnapshot` | `1`, ReliableOrdered | `WorldServer -> Client`: `uint RequestId`, `int PortId`, `uint PortRevision`, `MarketGoodsDto[]`, `CurrencyRatesDto`, `ActiveEventsDto[]` |
| `221` | `OperationReceipt` | `1`, ReliableOrdered | `WorldServer -> Client`: `ulong OperationId`, `Guid ClientRequestGuid`, `byte Status`, `uint DomainRevision`, `byte[] ResultPayload` |
| `222` | `RelayStampedEnvelope` | `0..2`, same delivery as the inner message | `WorldServer -> BubbleLeader`: `[uint BubbleId][uint BubbleEpoch][uint TrueSenderNetId][byte InnerMsgType][byte[] InnerPayload]`. Prevents a member from spoofing `SenderNetId` and tells the bubble leader who actually sent the request. |
| `223..228` | `ModPacketReliable`, `ModPacketUnreliable`, `ModStateWrite`, `ModStateDelta`, `ModStateBaseline`, `ModStreamChunk` | `0` / `2` / `3` | Public `SailwindCoop.ModApi` SDK: multiplexed mod transport with a 6-byte header `(uint ModId, ushort MessageId)`, `ModStateStore` / `WAL(18)` state, and `Channel 3` media streams (see [../mod-api/01-REGISTRATION-AND-WIRE-PROTOCOL.md](../mod-api/01-REGISTRATION-AND-WIRE-PROTOCOL.md)) |
| `254` | `BubbleControlEnvelope` | `0/2`, same delivery as the inner message / ReliableOrdered | `[ushort SubType][byte[] Payload]`: `0x5201` (`BubbleRelayExcludeSenderSubType` relays `ControlEvent`/`PumpStroke`/`ItemRequest` from the leader without echoing the message to the originating member), plus `100` (`ModBubbleControlSubType.VesselLinkLease`) and `101` (`VesselLinkRelease`) |
| `255` | `WorldAdminEnvelope` | `0`, ReliableOrdered | Operator commands and replies (`WorldAdminSubType`: `None=0`, `StatusQuery=1`, `StatusReply=2`, `SaveNow=3`, `Drain=4`, `Kick=5`, `Ban=6`, `ImportOwner=7`, `PauseToggle=8`, `EconomyAuthority=9`, `CommandResult=100`). `WorldServerHost.ExecuteAdminCommand` console commands: `help`, `players` (`list`), `status [--json]`, `panel-snapshot`, `save`, `pause [on\|off]`, `kick`, `ban`, `unban`, `bans`, `op`, `deop`, `ops`, `whitelist`, `modapi`, `plugins`, `drain`, `stop` |

## Routing with `MessageDirection` and `SessionGateway`

In [MessageDirection.cs](../../Net/MessageDirection.cs), `Accept(MsgType type, bool receiverIsHost, bool senderHandshaked)` still handles classic P2P and client-side filtering. `WorldServerHost` adds server-side filtering and helpers:
- **`AcceptOnWorldServer(type, senderHandshaked, senderIsBubbleLeader)`** accepts requests classified by `IsBubbleLeaderRequest`, state packets from the active `BubbleLeader` (`IsBubbleBroadcastState`), compatibility relays (`IsWorldServerModCompatRelay`), and `GameplayNotice` from the bubble leader.
- **`IsBubbleLeaderRequest(type)`** identifies members' deck and vessel requests (`ControlRequest`, `SteerRequest`, `MooringRequest`, `DamageRequest`, `PushRequest`, `WheelLockRequest`, `MooringCarryRequest`, `DirtRequest`, `AnchorRequest`, `PumpStroke`, `OarStroke`, `LightRequest`, `OrbRequest`, `InstrumentRequest`, `ItemRequest`, `ItemOperationRequest`, `ChartRequest`, `WindRequest`, `FishCatch`, `ResyncRequest`, `TradeSale`, `TradePurchase`, `RefitRequest`, `MissionAccept/Abandon/Deliver`, and `Vittles`/`OvenDoor`/`Clothesline`/`Pet`/`PostalBoard`/`Radio` requests). The server checks bubble membership and wraps the packet in `RelayStampedEnvelope` (`222`) with the actual `TrueSenderNetId` and current `BubbleEpoch`.
- **`IsBubbleBroadcastState(type)`** identifies state streams from the `BubbleLeader` (`BoatState`, `ControlState`, `AnchorState`, `MooringState`, `BoatDamageState`, `NpcBoatState`, `EnvState`, `HatchSnapshot`, `MooringCarryState`, `DirtState`, `WavePhases`, `ItemState`, `LightState`, `ItemExtra`, `ItemOperationResult`, `InstrumentState`, `OrbState`, `ChartState`, `StormState`, `TradeSaleReceipt`, `RefitState`, `Mission*`, `BubbleControlEnvelope` `0x5201`, etc.). The server forwards them only to members of the same `BubbleId` after caching `EnvState` / `WavePhases` for `BubblePrewarm`. Any member can send personal packets (`PlayerState`, `RodState`, `BeltState`, `CrewNote`, `PlayerSound`, `ChartCursor`), which the server stamps with `TrueSenderNetId` and forwards within the bubble.
- **`SessionGateway` ([SessionGateway.cs](../../Sync/Bubbles/SessionGateway.cs))** provides a single client interface (`SimulatesBoat`, `DrivesRemoteBoat`, `IsBubbleLeader`, `IsBubbleMember`, `RelayBubbleOrP2P`, `SenderNetId`). On the `BubbleLeader`, it accepts `RelayStampedEnvelope` only if `(BubbleId, BubbleEpoch)` matches.

## Passwordless sign-in, BIP-340 Schnorr (`coop_identity.key`), and one-click Steam joins

### Encrypted connection (protocol 144)

`HelloExt` mode 0 → `SecureOffer` → `SecureStart` → encrypted `HelloExtAck` mode 0 → encrypted `HelloExt` mode 1.

- **Keys.** The server has a permanent BIP-340 key in `server_identity.key` ([ServerIdentity.cs](../../WorldServer/Auth/ServerIdentity.cs)) and signs a temporary X25519 key with it. The temporary key is replaced every 10 minutes. The two datagram keys come from X25519 and HKDF-SHA256, salted with the transcript: protocol, world, both server keys, the challenge and the client's temporary key ([SecureHandshake.cs](../../WorldServer/Auth/SecureHandshake.cs)). The player signs the transcript, so a signature taken by an impostor server is useless on the real one.
- **Datagrams.** [SecurePacketLayer.cs](../../Net/Secure/SecurePacketLayer.cs) runs below LiteNetLib and seals whole UDP datagrams with ChaCha20-Poly1305: `[0x1F][8-byte counter][ciphertext][16-byte tag]`, 25 bytes more. A window of 1024 counters rejects repeats. It runs on LiteNetLib threads: no Unity calls and no logging there.
- **Before the keys** only the packets a login needs are read in the open. LiteNetLib keeps reliable packets with a future number, so one planted early would otherwise be delivered after the login as if the player had sent it.
- **The client** ([SecureClientLogin.cs](../../WorldServer/Auth/SecureClientLogin.cs)) accepts nothing but `SecureOffer`, `Reject` and `Disconnect` before the exchange. It keeps server keys in `BepInEx/config/SailwindCoop/known_servers.txt`; a changed key stops the login until the player accepts it, and a list that cannot be read stops it before the passcode is sent. Loopback servers are not tracked.
- **Limits.** The first join trusts the key it sees. LAN discovery and server status replies stay open. A Steam ticket is not checked.
- In-memory transports (tests) do not implement `ISecureWorldTransport` and keep the open login.
### Profiles without manual sign-in (`coop_identity.key` + `LocalInstanceSlot`)
Players do not need to register an account or enter a password by default:
1. On first launch, the client creates a 32-byte `secp256k1` private key in `BepInEx/config/SailwindCoop/coop_identity.key` ([IdentityStore.cs](../../WorldServer/Auth/IdentityStore.cs)). When multiple local instances run (`Tools/start-copies.ps1`), [LocalInstanceSlot.cs](../../Runtime/Session/LocalInstanceSlot.cs) assigns each its own profile and key file (`coop_identity_2.key`, etc.).
2. The `HelloExt` handshake has two phases with a key exchange between them (see above). The client first sends an open `RequestedMode = 0` with nothing but the protocol version. After the exchange it receives `HelloExtAck(Mode = 0)` encrypted, checks that its challenge and `WorldId` equal the signed offer, and signs `(ProtocolVersion, WorldId, IdentityPubKey, Transcript)` using **BIP-340 Schnorr** and sends `RequestedMode = 1` with the `Passcode` in `SteamTicketOpt`, plus `Capabilities` and `ClientModApis`. The server verifies the signature (`IdentityCrypto.Verify`) and deterministically derives a persistent `PlayerId = DerivePlayerId(IdentityPubKey)`.
3. If the same `PlayerId` reconnects on a new socket after a disconnect or a quick retry, the server closes the old session (`RejectReason.AlreadyConnected`, `reconnect-evicted`), calls `ReleaseDisconnectedPlayerHands` to return held items to `LastConfirmedSupport`, updates dice games and vessel handovers, and admits the new connection.
4. Private servers support `WhitelistIds`, `BlacklistIds`, and `AdminIds` (by `PlayerId` or hexadecimal `IdentityPubKey`), plus a shared `Passcode`. If a password is required, the 3D `GameMenuUI` / F8 menu opens the prompt directly without switching to the console.

### One-click joins through `SteamJoinLink`, including dedicated servers
Extend [SteamJoinLink.cs](../../Net/Transport/SteamJoinLink.cs) to support two formats:
- Format 1: `+sailwind_coop_join <17-digit SteamID64>` belonged to the removed peer-to-peer mode. It is still recognized, but starts no session.
- Format 2 (`Dedicated` with `AllowSteamFriendJoin = true`): `+sailwind_coop_join srv:<host-or-ip>:<port>`. A client already playing on the dedicated server sets the Steam Rich Presence `connect` key to this value. For a private or LAN IP without a public domain, the server can optionally supply `PublicEndpoint` from its configuration. Steam friends can click **Join Game** to launch Sailwind and connect directly to the dedicated server.

## Client join pipeline without a global `JoinPause`

A guest joining a Dedicated or Embedded session does not pause the live world:

```text
1. HelloExt (Mode=0 -> Challenge) / HelloExt (Mode=1, BIP-340 + Passcode) -> HelloExtAck (Mode=1)
     └─ Validate the protocol version, GameBuild (the 1.0.x family, SailwindBuildProfile.AcceptsNative), WorldId, and Capabilities/ClientModApis (SMC3).
        HelloExt retains CachedTemplateSha256 for compatibility; the server ignores this field.
2. TemplateCacheCheck (FileTransfer Ch.3)
     After the final HelloExtAck, the client checks the local template size and SHA-256 once.
     └─ On a cache hit, send TemplateRequest(ResumeChunkIndex = -1). On a miss, download the neutral
        template (SW_NEUTRAL_TEMPLATE_V1 marker or imported .save) subject to the chunk quota.
3. JoinBootstrap (BulkState Ch.2)
     └─ The server takes a "JBOT" snapshot at BaselineTick: WorldId, GameDay/TimeOfDay, PlayerRecord,
        VesselRecord[], and relevant ItemRecord[] (belt, hands, vessels, and items within 3000 m of spawn).
4. Local SaveContainer Synthesis & LoadGame ([ClientBootstrapSynthesizer.cs](../../Sync/Save/ClientBootstrapSynthesizer.cs))
     └─ For SW_NEUTRAL_TEMPLATE_V1, capture the base SaveContainer from the scene (or load it from .save bytes),
        clear other players' anchors and moorings, and apply vessels, items, and the profile. In Host multi-ship world
        with SkipDiskStageForLocalHost = true, the host stays in the scene without reloading; the guest runs LoadGame.
5. ClientBootstrapReady -> BubbleAssign -> ModStateBaseline -> CatchUpBarrier & SpawnGrant
     └─ The server sends BubbleAssign first so the client can set up CoopSessionContext, followed by compatibility
        sidecars and ModStateBaseline (WorldJoin), then CatchUpBarrier markers (Ch.0/1/2) and SpawnGrant.
6. CatchUpAck & Playing
     └─ The client waits for all CatchUpBarrierSeq values, applies queued ModStateBaseline messages, moves to the
        assigned pose or vessel, sends CatchUpAck, and dismisses the loading screen. Other bubbles never pause.
```

If the delta queue overflows at step 5 because a client's disk is extremely slow (loading takes more than 30 seconds), the server cancels **only that join attempt** and releases the memory without affecting other players.

## Session acceptance criteria

| Scenario | Expected behavior |
|---|---|
| `SailwindCoop.Server` without Unity or a GPU | Builds for `.NET 10` (`net10.0`), runs on Windows/Linux/Docker, holds `world.lock` with `FileShare.Read`, calls `PollNetwork()` with a `1–2 ms` delay and monotonic `_logicOffsetMs` values, and runs for days with no connections. |
| `Host multi-ship world` via Steam (one click) | `EmbeddedHostController` loads the active `slot0..5.save` without reloading the scene. Friends join through `SteamJoinLink`. |
| Joining a world in motion (`Dedicated`) | A third client joins using a cached `template.save` while two crews sail in different seas. Both crews experience `0 ms` of pause time and no RTT spike. |
| Spoofed `SenderNetId` or stale `BubbleEpoch` | The server and clients discard packets from earlier epochs. `RelayStampedEnvelope` prevents players from issuing commands as someone else. |
| Fast reconnect with the same `PlayerId` | The old session closes, held items and controls are released, and the client returns to its own profile and support surface. |
