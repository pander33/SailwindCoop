# Adding multiplayer support to a Sailwind mod

Start with one interaction. For a ship's bell, decide who accepts the pull and who hears the sound. For a gunport, also save whether it is open so a late joiner sees the right model. For a cannon, decide who consumes the ammunition and applies recoil. These are three different uses of the same API.

The client API, source bridge ABI and server Contracts are each at version 1. Protocol 158 carries mod traffic. **The published 0.20.1 client lacks the discovery and body events described below.** Check the capabilities of the installed client even if the SDK and client version numbers match. Updating the source bridge alone cannot add events to that client. Retain one bridge instance for the plugin lifetime. New source-bridge consumers can call Dispose when replacing it or unloading the plugin. Disposal detaches instance callbacks on runtimes that expose subscriptions; on older runtimes it suppresses callbacks without detaching the runtime references. It does not unregister the mod schema or your separately registered handlers.

## What belongs in your mod

| Your change | SailwindCoop supplies | Your integration |
|---|---|---|
| HUD, camera, textures, language | Optional session and player information | Keep local preferences local. Skip registration if no shared data or Co-op feature is needed. |
| New playable hull | Identity for known vessels, copies, local bodies, simulation assignment and supported native boat systems | Install the same hull assets on participating clients. Give saveable parts stable IDs. Bind custom components for each copy. Verify the rig and controls your design uses. |
| Bell, door, winch, gun, engine | Message routing, replicated state and simulation ownership | Send the interaction once. Run forces and timers on the current simulator. Apply sounds, poses and indicators locally. Save lasting results. |
| Launch, tender, NPC or towed object | Vessel lookup for registered boats, bubble links and interpolation | Define spawn, parent identity, launch, recovery and despawn. A child object does not become an independently simulated vessel just by subscribing to its parent. |
| Item, recipe or shop | Item IDs, prefab registration, state and negotiated world operations | Declare stable content IDs, attach behavior on load, submit one operation for shared costs and outputs. See [Lantern Crate](../../Tools/ModApiSamples/LanternCrate/README.md). |
| Building, port, player progression or world timer | Scene, player and global keys, authority changes and shared game time | Choose a stable place key or player GUID. Release scene leases, restore the baseline and advance timers once. See [Open World](../../Tools/ModApiSamples/OpenWorldSample/README.md). |

## Register once

1. Copy the C# 5 source bridge into your BepInEx project. Keep the soft dependency on `com.sailwind.coop` as shown in the [client starter](../../Tools/ModApiSdk/ClientStarter/SailwindModStarter.cs). This lets the same DLL load in Solo without SailwindCoop. A plugin that directly references `SailwindCoop.ModApi` needs the matching runtime types at load time.
2. Register once in `Awake` under your stable BepInEx GUID before joining. A late ClientOptional registration can be accepted locally, but is not negotiated into a live session; reconnect to receive SessionStarted and the baseline. Use `TryCreate` for ordinary registration. If your mod implements **all** shared behavior previously supplied by an adapter, use `TryCreateSelfSynced(..., out bridge)` instead. It tells Co-op to stand down its adapter for that GUID. A partial integration should keep the adapter and avoid duplicating its work.
3. Use `PolicyClientOptional` for optional overlays, `PolicySessionSymmetric` for shared session mechanics and `PolicyWorldCritical` when a saved world depends on your content. Server inventory requirements still apply. Fingerprint gameplay settings deterministically. Exclude local key bindings, volume and graphics preferences.
4. Subscribe before joining. In `SessionStarted`, seed local views and read `bridge.GetSessionCapabilities()`. Check again when acting. `CanRunSolo` permits your Solo path. During `Pending`, wait. For a mismatch or unavailable feature, keep unaffected features running and show `Status` and `Reason`. `IsReady` can be true with zero compatible peers. Check `IsPeerCompatible` for a specific recipient and `HasServerEndpoint` for a server companion.

## Connect a new ship

Register the ship with the game's save system. Use free native `SaveableObject.sceneIndex` values from 1 through 9999, keeping each saveable part distinct. New clone blocks start at 10000. Older worlds can have copies below 10000. Use the reported clone flag. Keep the full `ushort` slot, including values above 255. Multiple embark frames of one saveable share a primary boat index.

| Value | Use it for | Lifetime |
|---|---|---|
| Template index | Selecting every copy of a design | Keep stable across releases |
| Vessel GUID | Saved mechanics, identifying the target of an outstanding command | One vessel in one world |
| Boat slot | Current physics, RPC routing and vessel state calls | Can move or be reused |
| Body `Transform` | Attaching local visuals and converting poses | Can unload or be replaced while the GUID stays the same |

Use the following members inside a plugin that imports `System`, `System.Collections.Generic`, `UnityEngine` and `SailwindCoop.ModBridge`. Call `Observe` once after registration, passing the ship's actual root template index. Use zero to observe every design.

```csharp
private IDisposable _watch;
private readonly Dictionary<Guid, Transform> _bodies = new Dictionary<Guid, Transform>();

private void Observe(CoopModBridge bridge, int template)
{
    _watch = bridge.WatchVesselBodies(
        (slot, id, type, clone, body) => _bodies[id] = body,
        (slot, id) => _bodies.Remove(id),
        template);
}

private void OnDestroy()
{
    if (_watch != null) _watch.Dispose();
    _bodies.Clear();
}
```

The watch returns `null` when unavailable. It runs on the Unity thread, includes already active bodies on its first update, releases old bindings before replacements and survives reconnects. A first callback can arrive after simulation authority. Detach handlers should release their own event handlers, visuals and interpolation buffers even if Unity has destroyed the old body. Keep saved state on unload. Brief hide/show transitions between scans can coalesce.

### Route a deck action

1. Resolve the slot with `TryGetBoatIndex`. Capture the GUID at input time with `TryGetVesselInfo` or, on an older runtime, `TryGetVesselId`. If identity is unknown, defer just this action.
2. Send one request using `SendRpcToBubbleLeader`. Include the slot, GUID and a stable part key such as `port/2`. Never use the first matching ship, global object names or Unity instance IDs. Let the same handler serve a local leader.
3. In the handler, resolve identity again and check `SimulatesBoat(slot)` immediately before changing physics. Stop on `VesselSimulationReleased`. After `VesselSimulationAcquired`, read the new baseline before advancing elapsed time. The player hosting an Embedded world can be a follower.
4. Publish durable values under `ScopeVessel`. A gunport's open state belongs here. A bell sound is a transient event. Replaying a baseline must never fire a cannon, consume another round or replay old audio.
5. For moving parts, capture a pose with `bridge.TryToBoatLocal(slot, pos, rot, out localPos, out localRot)`. Skip the sample on failure. Timestamp snapshots with `CoopModBridge.TryGetNetworkTimeMs`, bind a boat-local interpolator per instance and apply output only when `SampleInterpolator` succeeds. Recreate it when the body changes. For free world objects use origin-stable coordinates.

See the [deck mechanic](../../Tools/ModApiSamples/DeckMechanicSample/README.md) for a working request format and cleanup. An RPC reply or `SetState` success acknowledges local processing. For a paid action, wait for a server receipt.

## Discover existing entities

| Optional source bridge capability | Calls | When absent |
|---|---|---|
| `HasEntityDiscovery` | `GetBubblePeerNetIds()`, `TryGetPlayerId`, `GetTrackedItemIds(prefabIndex)` | Use existing events and known objects. An empty result cannot establish an empty world. |
| `HasVesselDiscovery` | `GetVesselBoatIndices(template)`, `TryGetVesselInfo`, `TryGetVesselBoatIndex` | Use `TryGetVesselId` for known slots. Defer features that require a complete list or a template match. |
| `HasVesselBodyEvents` | `WatchVesselBodies` | Use a known slot and `TryGetBoatBody` when needed. Leave automatic attachment off if identity is ambiguous. |

Typed integrations use `handle.Entities as IModEntityDiscovery` and `handle as IModVesselBodyEvents` with a runtime that contains those interfaces. Vessel lists describe known manifests, including distant ships. Item lists describe the local projection only. Filter zero selects all templates. Seed once, then merge bubble and item events by ID. Resolve `TryGetItem` again before use. A player directory entry can arrive later than the bubble assignment. Retry on `PeerJoinedSession`. Clear session NetIds, pending visuals and temporary references on `SessionEnded`.

## Save state and update your mod

- Choose one writer for each key. With bound state, check `HasOpenWorldScopes`, world status and `IsAuthorityFor`. Restore with `BindState` and call `MarkChanged` after a change. Keep raw and bound encodings on separate keys. For hours use `TryGetSharedGameHours` when available.
- For a conditional mod-state update use compare-and-swap and inspect its receipt. For a payment combined with item or state changes check `HasWorldOperations` and `IsWorldOperationAvailable`. Save the operation ID and terms before submitting. Query the same ID after a timeout or reconnect. See [saved actions](../../Tools/ModApiSamples/OpenWorldSample/SavedWorldActions.cs).
- Keep message IDs, state keys, template IDs and part keys stable. Change the schema when older peers cannot read the new format. Plan migration of persisted rows on a copy of the world before distributing a breaking update. Increasing a schema number does not convert saved bytes.
- Document which builds, required assets and optional server plugins your release uses. Ship your plugin and its own assets. The author SDK stays with the developer.

## Before claiming multiplayer support

| Scenario | Expected result |
|---|---|
| Solo without Co-op, older ABI 1 client, missing optional peer | Solo still loads. Only unavailable features remain off. |
| Embedded and Dedicated with two copies of one design | Acting on one copy never moves the other. Each action has one writer. |
| Late join, split, merge and leader disconnect | The new simulator resumes from state. Persistent controls match and one-shot effects stay silent. |
| Hide, restore, replace a hull and reuse its slot | One attachment per current body. Delayed commands for the previous GUID have no effect. |
| Reconnect and restart after a pending purchase | The same operation ID resolves without a duplicate charge or output. |

These are acceptance scenarios for the mod author. Building the SDK and running offline checks cannot certify a particular ship's Unity hierarchy, rig, custom controls or physics.
