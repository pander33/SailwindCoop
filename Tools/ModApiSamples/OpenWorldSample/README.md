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

### Purchases that survive a lost answer

`SavedWorldActions.cs` runs both paid actions and `SavedActionsFile.cs` keeps their notes. `true` from `TryBuyHouse` or `TryExchangeItemForTwo` means that the action is saved and its outcome will come through `onDone`. `false` means that nothing was sent and nothing will be.

- The request ID and the terms are written to a file in the BepInEx config folder before the first message. If the file cannot be written, nothing is sent.
- Without an answer, the sample asks the server about that ID (`QueryWorldOperation`). If the server has no receipt, it offers the same terms again under the same ID (`RetryWorldOperation`). One ID is applied at most once, so the player never pays twice. The pause between questions grows from 5 to 60 seconds. A boat exchange records the persistent vessel GUID alongside its original slot; it queries receipts even when the hull is absent and offers the saved terms only when the current local vessel map confirms the same GUID at the original slot. Old boat-slot-only notes remain query-only. If the hull moved or disappeared, an unknown outcome is not declared failed and the sample does not choose another ID or slot. This client-side guard cannot rule out a concurrent server slot change after the check: the existing World Operations wire carries the slot, not the GUID. A strict server-enforced target identity would require an additive GUID-targeted operation.
- The note is removed only after `onDone` (or `ActionFinished` after a restart) has returned. If your code throws or the game closes first, the same ID and result come again. Make that code recognise an ID it has already handled.
- After a crash or a closed game the sample goes on by itself when the player joins that world again, and shows a message with the outcome.
- The file is separate for each world and player. The world is recognised by a random mark (global key 6) that the first player with this sample writes. A purchase is never completed in another world. The mark is requested with one ID per session. If the server refuses it, buying stays off for that session.
- A refusal is final: not enough money, an item that is gone, or a place that someone else bought first. Nothing has changed, and the entry is removed. An attempt after that is a new purchase with a new ID.
- If the file is damaged or cut off, the sample keeps it, runs nothing from it, reports it in the log and turns buying off for that session. A save that fails or is interrupted leaves the previous note in place (`.txt` or, after an interrupted replace, `.txt.bak`; a `.tmp` file is never read).

Requires a Co-op runtime exposing `HasOpenWorldScopes`; without it, the sample disables itself. The timer and world-day demo additionally need `TryGetSharedGameHours`, and the timer `HasClockOrderedItemView`. On runtimes without the confirmed binding view, only the counter controls are disabled; the independently supported timer keeps working. No native-clock fallback is used. House purchase and item exchange require `HasWorldOperationRetry` and `IsWorldOperationAvailable(Id)` (not available in Solo). A managed test or successful build is not live two-group acceptance.
