# Saved-Key Transaction Recovery Sample (`CoopModBridge`)

This zero-dependency C# 5.0 sample demonstrates the public **saved-key ModApi transaction** lifecycle on WorldServer multiplayer sessions (as well as standalone **Solo** mode when `SailwindCoop.dll` is not installed).

## What this contract covers

- **Covered:** Atomic multi-key CAS + WAL mutations on mod-owned state (`SubmitTransactionWithKey` / `SubmitMultiCasWithKey`), canonical parameter + mod identity binding (`MTM1` receipt metadata), read-only status queries (`QueryTransactionStatus` with zero WAL/state mutation), and client-side uncertainty fencing (`IsTransactionUncertain` / `AcknowledgeUncertainTransaction`).
- **Not covered:** Vanilla wallet debits and vanilla `ShipItem` spawning. Client mod-state CAS does **not** atomically debit vanilla player gold or mint vanilla items. For vanilla economy/item coupling, use `WorldContent` (see [`LanternCrate`](../LanternCrate/README.md)) or a `.NET 10` Dedicated server plugin (`SailwindCoop.Server.Contracts`).
- **Per-world file scoping:** Always scope `intentFilePath` per world and player profile so an unresolved intent from World A is never queried against World B.

## Lifecycle flow

1. **Check capability:** When `CoopModBridge.IsCoopLoaded` is `true`, verify `CoopModBridge.HasSavedKeyTransactions` (older bridge v4 builds without saved-key support return `false`; standalone Solo without `SailwindCoop.dll` supports saved-key transactions locally even though `HasSavedKeyTransactions` is `false`).
2. **Persist before send:** Generate a stable `Guid clientRequestKey` and durably persist the key together with its canonical parameters (flushed and atomically replaced on disk) **before** calling `SubmitMultiCasWithKey`. Fail closed if an existing intent file is corrupt.
3. **Handle receipt statuses:**
   - `ReceiptApplied` (`0`) / `ReceiptDuplicateCached` (`1`): Committed exactly once on the server; clear the local intent record.
   - `ReceiptRejected` (`2`): Pre-commit validation/policy rejection (no WAL write); safe to clear and inform the user. As the answer to a **status query** it only means "ask again later" (for example, a rate limit): it says nothing about the original transaction, so keep the intent record.
   - `ReceiptConflict` (`3`): Either a CAS revision race (`revs.Length > 0`, returning current revisions; no commit occurred) OR reuse of the same `ClientRequestGuid` with different parameters or by a different mod (`revs.Length == 0`).
   - `ReceiptPending` (`5`): This `(ModId, ClientRequestGuid)` is already in flight locally; wait for the active attempt instead of re-sending.
   - `ReceiptUnknownOrArchived` (`4`): Timeout, disconnect, or missing/evicted receipt. SailwindCoop marks the key **uncertain** for the current world (`IsTransactionUncertain(key) == true`) and blocks automatic re-submission across reconnects.
4. **Recover without double-execution:** After reconnecting to the **same** world (while `CoopModBridge.IsInSession` is `true`), call `QueryTransactionStatus(key, onStatus)` (read-only 0-op `DurableWalTransaction`).
   - If the server still holds the receipt (including after a crash + WAL replay or checkpoint reload), it returns `ReceiptDuplicateCached` with the exact `OperationId` and `Revisions[]` and clears the uncertain fence.
   - If the server returns `ReceiptUnknownOrArchived`, do not automatically submit a new key; inspect authoritative replicated state first, then call `AcknowledgeUncertainTransaction(key)` to retire the key. Never treat a lost reply, rate-limit, or archived receipt as proof that the operation failed.

## Verification

`Tools/RuntimeSmoke/ModApiSmokeTests.cs` compiles [`SavedKeyTransactionSample.cs`](SavedKeyTransactionSample.cs) together with [`Tools/ModApiSdk/CoopModBridge.cs`](../../ModApiSdk/CoopModBridge.cs) under `CSharpCodeProvider` (C# 5.0, `TreatWarningsAsErrors = true`, zero reference to `SailwindCoop.dll`) and exercises its Solo persistence/reload/conflict paths and bound disconnect/recovery/archive-retirement paths on every smoke run.
