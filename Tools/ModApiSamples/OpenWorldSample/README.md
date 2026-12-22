# Open World Sample

This BepInEx 5 client mod adds a held-item timer, a visit counter for each vessel, and one calendar counter for the whole WorldServer. It uses the SDK source bridge, not a reference to the Co-op DLL.

### Try it with a held item

1. Build with `dotnet build OpenWorldSample.csproj -c Release -p:GameDir="PATH_TO_SAILWIND"`. Copy only `OpenWorldSample.dll` to the test game's plugins. Building does not install anything.
2. Join a WorldServer and pick up a networked item. Press **Left Ctrl + Left Shift + F7** to start or reset its six-game-hour timer. Only the player currently allowed to write this item's state can start it. The message says the save was queued, not that the server already committed it.
3. Press **Left Ctrl + F7** to read the held item's timer without changing it. Hand the item to another player using the same sample, or reconnect after the server has stored the timer. The remaining time includes the time spent apart, including skipped game hours. Both shortcuts can be rebound in this sample's BepInEx configuration.

The countdown advances with confirmed WorldServer calendar packets, including sleep, not the local sun, photo mode, or the observer's wall clock. A backwards correction cannot extend a timer; a new join waits for its own first sample. The binding captures the **remaining duration at the time of the save**, in the same eight-byte format as earlier versions of this sample. The timer uses `BindStateAfterWriteClock`: if its state arrives before the corresponding world clock, that item waits for the clock instead of expiring early. It applies elapsed hours once and then counts down against confirmed world time. If the item previously showed a timer and a newer value is waiting, the display says it is unavailable or still syncing; it never presents the old value as the new one. Other keys are unaffected. The counters have their own ordered registrations. Reads never enqueue a save. Missing clock, missing item and an inactive mod do not invent state. The timer never moves or consumes the item.

### Try the counters

- Aboard the vessel you simulate, press **Left Ctrl + Left Shift + F6** to record one visit. Press **Left Ctrl + F6** to read the visits last observed from the server and the number of completed world days. It also works ashore for the calendar. No record, unavailable state or a future clock stamp shows **not observed**, not zero. Both shortcuts are configurable.
- A queued visit is not a receipt. A change of simulator before the save can discard it. Visitors without authority can read, but cannot increment; an inactive sample cannot write. Ship records follow a persistent vessel UUID, not the current index, port, avatar or installer. The old illustrative index-based value (key 2) is left untouched; the UUID-checked counter uses key 5.
- The world executor writes the last completed calendar day (key 3). Day zero means no day has yet been completed. If the confirmed clock advances from day two to day seven during sleep or absence, the result is seven. Repeated notifications and executor changes do not add another day. A fresh client reads the saved record from that world; it does not carry one over from the previous world.

### Other hooks for mod authors

- `StartItemTimer(itemId, hours)` and `TryReadTimer(itemId, out remaining)` expose the per-item clock-ordered timer on the game thread.
- `VisitCurrentBoat()` queues a visit on the local vessel (`ScopeVessel`) if this client simulates it; `TryReadBoatVisits` reads the server-observed value. The elected world executor records the completed world days (`ScopeGlobal`). Both counters use the optional, registration- and session-bound `OpenConfirmedBindingView` on an ordered binding; they do not depend on the item's local presentation or the transport.
- `ObservePlace` / `ClosePlace` open and release scene interest (`AcquireScene`).
- `TryBuyHouse(houseKey, currencyRegion, buyerPlayerId, onDone, out requestId)` atomically charges currency and writes the buyer's `Guid` into `ScopeScene` using `WorldOperation.PutBoundState(..., expectedRevision: 0u)`; `CanUseHouse(houseKey)` checks crew access with `CoopModBridge.IsCrewmate`.
- `TryExchangeItemForTwo(sourceItemId, outputPrefabA, outputPrefabB, boatIndex, spawnPos, onDone, out requestId)` atomically consumes one item, creates two items on a boat (`boatIndex.HasValue`) or shore (`null`), and initializes their `BoundItemTimers` via `WorldOperation.CreatedItemBoundState`.
- `TryRecoverPendingOperation(requestId, onStatus)` queries an earlier receipt via `CoopModBridge.QueryWorldOperation` without re-submitting.

Requires a Co-op runtime exposing `HasOpenWorldScopes`; without it, the sample disables itself. The timer and world-day demo additionally need `TryGetSharedGameHours`, and the timer `HasClockOrderedItemView`. On runtimes without the confirmed binding view, only the counter controls are disabled; the independently supported timer keeps working. No native-clock fallback is used. House purchase and item exchange require `IsWorldOperationAvailable(Id)` (not available in Solo). A managed test or successful build is not live two-group acceptance.
