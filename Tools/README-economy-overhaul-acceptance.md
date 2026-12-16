# Economy Overhaul: acceptance and isolation

Successful automated checks prove the listed contracts and fixtures, not full
Economy Overhaul compatibility. Do not activate an experimental catalog on an
existing server world or mix the independent pricing and lending modes.

## Offline CI or developer preflight

On Windows, run from a clean SailwindCoop checkout with the verified game and
Economy Overhaul 1.2.4 binaries available as **read-only inputs**:

```powershell
pwsh -File Tools/EoCarrierAcceptance.ps1 -GameDir 'D:\SteamLibrary\steamapps\common\Sailwind' -FullRuntime -EoAdapters
```

Add `-EconomyOverhaulDll` if the reference DLL is outside the default layout.
The script builds the exact checkout into ignored local output rather than the
live BepInEx installation. It runs managed metadata checks, Full client build,
client and wire fixtures, Dedicated persistence/replay fixtures and EO adapter
fixtures in separate processes. The fixture wallets, profiles and worlds are
temporary; they are not pricing evidence and must not be copied to a server.
The script never launches the game or writes the game install or native saves.

## Before any live run

- Use two disposable Windows OS profiles or VMs, with independent game copies,
  native save folders, Windows-user settings and disposable test identities.
  For Steam Classic, use two distinct authorized test Steam identities that
  can already run the game. Do not reuse the production save or Steam Cloud.
- A different executable copy, working directory, log path, or `-coop-slot`
  is **not** profile isolation. The installed game's native `SaveSlots`
  resolves both saves and backups through Unity's
  [persistentDataPath](https://docs.unity3d.com/2019.4/Documentation/ScriptReference/Application-persistentDataPath.html).
  Startup settings use Windows-user
  [PlayerPrefs](https://docs.unity3d.com/2019.4/Documentation/ScriptReference/PlayerPrefs.html).
  Verify that both native roots and settings hives are separate from the
  normal profile and from each other before launching. If not, stop after
  offline checks.
- For Dedicated, give the isolated server a new world ID, a distinct empty
  world directory and an explicit test configuration. Bind it to the private
  test network only. Disable public/friend endpoint advertisement and mod sharing
  in this fixture. Do not copy production identities, secrets, or world files.
- Keep the matching game/EO build and settings fixed. Record the exact
  SailwindCoop commit, client edition, server version, verified game/EO hashes,
  provider kind and case result. The manifest or log must distinguish
  **fixture-only**, **live pass**, **live fail**, and **unsupported**.

## Live cases

Run independent scratch worlds for legacy delegation, verified pricing, and
any optional WAL operation that requires a different world configuration.

| Path | What to exercise after the offline pass | Current scope to record separately |
|---|---|---|
| Classic native trade/FX | Buy and sell from two users at a warehouse; compare stock and wallet after both actions, midnight, rejoin and host reload. Check the original's cargo-condition feedback. | EO economics are hosted by the game. The authoritative Classic carrier option is separate and deliberately disables EO bulk cart checkout in that mode. |
| Classic shared-wallet carrier | Open the native load mode with empty hands; select a sealed non-mission crate and confirm. Withdraw after storage age changes; observe the same dry dock placement from the other client. Interrupt before and after checkpoint and verify receipt and wallet exactly once. | Steam and shared host wallet only; no personal-wallet or LAN crash-safe carrier claim. |
| Dedicated delegated EO | Buy/sell via native EO, observe condition, trader identity, stock, FX and demand from two clients. Change the elected economy leader and reconnect; verify necessary state before the next action. | Accepted leader state can persist; this is not a headless EO simulation or a per-trade WAL. |
| Dedicated verified pricing | Collect real matching reference quotes first. Test stock contention, insufficient funds, a stale quote, valid buy/sell, crash after commit before reply, and reconnect. Verify exact wallet, item ID, stock and receipt. | Profile-bound warehouse goods, currencies, grade and stock ranges. Frozen reference prices are not live world-price simulation. |
| Dedicated managed carrier | Capture a supported carrier and confirm a paid deposit and age-changing withdrawal. Use a payer, nearby observer and late join. Check release on disconnect, replay on restart, exact wallet and visible cargo. | Unlisted carriers fail closed in this pilot; captured FX and admitted item shapes are fixed. |
| Finance | Check which actor can read, use or sell collateral, and measure balances before/after disconnect, authority migration and an explicit decline. Verify legacy delegation and the single-lender atomic credit pilot separately. | Atomic pilot covers one qualifying crate, origin settlement and personal funds. Defaults, lost collateral, bottomry, rentals and converted credit are not full parity. |
| Offices and missions | Check that clerk wages use the right regional treasury and never a guest wallet. Test expiry at midnight, non-authority handoff, restart and late join. Updated clients on receipt-capable Dedicated worlds use the same treasury-only transaction whether or not they are the elected authority. It refuses an underfunded treasury without charging a personal wallet. Older binaries and Classic native payments are not covered by this transaction. Exercise accepted mission identity and recurrence separately. | Native office conversion/upgrades, leases, guest treasury control and unrestricted mission parity require separate verification or implementation. |

A test is not a live pass unless the expected item, wallet, world state and
second-client view were observed. A refusal is a pass only when the expected
operation was unsupported or stale and no economic or physical state changed.
