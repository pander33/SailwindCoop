# Open World Sample

This BepInEx 5 client mod gives a networked item a timer that follows the world's game hours. It uses the SDK source bridge, not a reference to the Co-op DLL.

### Try it with a held item

1. Build with `dotnet build OpenWorldSample.csproj -c Release -p:GameDir="PATH_TO_SAILWIND"`. Copy only `OpenWorldSample.dll` to the test game's plugins. Building does not install anything.
2. Join a WorldServer and pick up a networked item. Press **Left Ctrl + Left Shift + F7** to start or reset its six-game-hour timer. Only the player currently allowed to write this item's state can start it. The message says the save was queued, not that the server already committed it.
3. Press **Left Ctrl + F7** to read the held item's timer without changing it. Hand the item to another player using the same sample, or reconnect after the server has stored the timer. The remaining time includes the time spent apart, including skipped game hours. Both shortcuts can be rebound in this sample's BepInEx configuration.

The countdown advances with confirmed WorldServer calendar packets, including sleep, not the local sun, photo mode, or the observer's wall clock. A backwards correction cannot extend a timer; a new join waits for its own first sample. The binding captures the **remaining duration at the time of the save**, in the same eight-byte format as earlier versions of this sample. The timer uses `BindStateAfterWriteClock`: if its state arrives before the corresponding world clock, that item waits for the clock instead of expiring early. It applies elapsed hours once and then counts down against confirmed world time. If the item previously showed a timer and a newer value is waiting, the display says it is unavailable or still syncing; it never presents the old value as the new one. Other items and ordinary bindings, such as the boat visit counter, do not wait. Reads never enqueue a save. Missing clock, missing item and an inactive mod do not invent state. The timer never moves or consumes the item.

### Other hooks for mod authors

- `StartItemTimer(itemId, hours)` and `TryReadTimer(itemId, out remaining)` expose the per-item clock-ordered timer on the game thread.
- The elected world executor records the shared world day (`ScopeGlobal`).
- `VisitCurrentBoat()` records a visit on the local vessel (`ScopeVessel`) if this client simulates it; `TryReadBoatVisits` reads the projection.
- `ObservePlace` / `ClosePlace` open and release scene interest (`AcquireScene`).
- `TryBuyHouse(houseKey, currencyRegion, buyerPlayerId, onDone, out requestId)` atomically charges currency and writes the buyer's `Guid` into `ScopeScene` using `WorldOperation.PutBoundState(..., expectedRevision: 0u)`; `CanUseHouse(houseKey)` checks crew access with `CoopModBridge.IsCrewmate`.
- `TryExchangeItemForTwo(sourceItemId, outputPrefabA, outputPrefabB, boatIndex, spawnPos, onDone, out requestId)` atomically consumes one item, creates two items on a boat (`boatIndex.HasValue`) or shore (`null`), and initializes their `BoundItemTimers` via `WorldOperation.CreatedItemBoundState`.
- `TryRecoverPendingOperation(requestId, onStatus)` queries an earlier receipt via `CoopModBridge.QueryWorldOperation` without re-submitting.

Requires a Co-op runtime exposing `HasOpenWorldScopes`; without it, the sample disables itself. The timer and world-day demo additionally need `TryGetSharedGameHours` and `HasClockOrderedItemView`; house purchase and item exchange require `IsWorldOperationAvailable(Id)` (not available in Solo). A managed test or successful build is not live two-group acceptance.
