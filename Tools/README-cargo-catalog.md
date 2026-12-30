# Exporting the Dedicated Cargo V1 market catalog

Cargo V1 uses a server-owned catalog. Export it on a machine that has a legitimate Steam install of Sailwind; the dedicated server itself does not need the game or Python.

Supported input: **Sailwind 1.0.2**, Steam app 1764530 build **27229928**. Use Python 3.11+ with **UnityPy 1.25.4** in an isolated environment. The exporter checks the SHA-256 of every source it reads against this build. It never runs the game and does not read player saves, credentials, or client-reported markets.

From the SailwindCoop repository:

```powershell
py .\Tools\export-vanilla-cargo-catalog.py --game-dir "D:\SteamLibrary\steamapps\common\Sailwind" --output "$env:TEMP\cargo-market-v1.json"
Get-FileHash "$env:TEMP\cargo-market-v1.json" -Algorithm SHA256
```

Choose a new output file in an existing folder outside the game install. The exporter refuses to overwrite an existing file or to read a changed asset build. Copy the generated catalog, not the Unity assets or managed assembly, to the Dedicated server's world directory as `cargo-market-v1.json`, before intentionally enabling Cargo V1. Keep the sum with the deployment backup. Never replace the catalog of a running world with one exported from a different game build. Follow the main Dedicated guide for activation and migration.

## Content and limits

- All 32 market IDs tie to the vanilla port registry. The recorded position, spawn, rotation and warehouse trigger come from the installed scene and its transform chain. Their X/Z positions agreed with this repository's independently surveyed port data to within 0.06 m.
- The 62 payable goods use native Good IDs and verified SaveablePrefab indices. The missing good slot 45 and the zero-price good 51 are excluded from this payable lane. Buyability incorporates the port restrictions; the server must still apply the current supply threshold. Serialized thresholds can be negative.
- Supply coefficients, local currency defaults, formulas' constants, and prefab health/amount are initial inputs, **not** a snapshot of a live world's prices, wallets, or stock. No market should reseed over an existing committed state after restart.
- For a vanilla purchase, quote the current supply and then decrease supply by one. For a sale, quote at current supply plus one before increasing supply. Both apply the local currency rate even with no exchange fee.
- Exporting proves neither the live Unity UI behavior nor full economy parity for mods or daily economy. This is the data source for the explicitly supported Dedicated path.

## Comparing Sailwind 1.0.3 without enabling it

The exact Steam build **27456040** can be inspected with the same extractor. It verifies all
15 input hashes and writes a non-deployable audit document. Do not copy this output to a world.
The optional comparison checks the warehouse constants already shipped for 1.0.2: port and good
IDs, prefab indexes, currencies, static pricing and limits, and the merchant anchor and sale
trigger at game float precision. The audit also checks the serialized 1% exchange fee. Its
pickup coordinates use `market.position + Vector3.up`, as vanilla does, including tilted
warehouses. Live checkout uses that placement for new cargo only. Format 1 export, the
existing catalog pin, merchant anchors, and saved cargo coordinates are unchanged.
It does not certify live supply or FX rates, the shelf or mission scenes, Economy Overhaul,
or a saved world's configured catalog.

```powershell
py .\Tools\export-vanilla-cargo-catalog.py --game-dir "D:\SteamLibrary\steamapps\common\Sailwind" --audit-build 27456040 --compare-warehouse .\WorldServer\Economy\VanillaWarehouse102.cs --output "$env:TEMP\sailwind-1.0.3-market-audit.json"
```

## Comparing retail 1.0.7

`--audit-build 27660374` binds all 15 independent retail sources. None of their hashes
equals its 1.0.2 counterpart. The exporter decodes 32 ports and 62 payable goods (1,984
port/good combinations). `--compare-warehouse` checks the compiled static Warehouse102
fields at native float precision; `Tools/Test-CurrentCargoAssetAudit.ps1 -GameDir <game>`
also checks mislabeled builds, the non-deployable format and overwrite protection. The
serialized production rates and starting FX are not the current stock, demand, reputation
or exchange rates of a running world. Do not copy the audit directly into a world.
