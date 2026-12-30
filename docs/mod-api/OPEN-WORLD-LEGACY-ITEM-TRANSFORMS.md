# Open World: legacy native item operations

## Better Fishing 1.7.2

This is a save-format bridge, not a reconstruction of past inventory. The released DLL (MVID `1158c116-ff6f-4aeb-9ac4-af57afcecc8f`, SHA-256 `21D1A5909D9483E978FE1CB40A09DD042A44A057973EBBEFCBF7D7E6E00FACA3`) writes one fitted-lure discriminator into `SavePrefabData.extraValue0`. The shipped `tools_bundle` (SHA-256 `456D5DD1EA7365A547E9C63EEF35F599C5658EB523D68F10B64CAD5A53E5985E`) maps spoon, swimbait and topwater to #803, #804 and #805 (each health 0, amount 12). Native unequipping instantiates the pristine prefab, sets it sold and picks it up; it does not restore wear from an earlier inventory item.

On **Host this game** only, the active qualified adapter can seed the normal canonical lure slot for a sold, working rod #95 with tag exactly 1, 2 or 3. This occurs in private genesis before the first checkpoint/WAL record. The reader validates slot identity, both item revisions, encoded fields and every candidate rod. Normal changes keep the incoming item’s actual properties, and a duplicate returns the same item, not a second one. A zero field is indistinguishable from an unspecified visual; an arbitrary file, an already running world without a slot, damaged rods and other releases are not migrated. Historical releases with a similar name or GUID are not proof of numeric prefab identity.

## RadRefinements 1.10.0 on Sailwind 1.0.7

The native knife handler exists in the 1.10.0 DLL (MVID `291a3243-3939-4790-8d78-0fe43e70203a`, SHA-256 `14ABD24E439C021EDB6AEA286EBC94B52354D3D2A24377A80BC250B17654D567`); 1.11.0 removes it in favor of the game's hatchet. This adapter does not replace the hatchet or Better Fishing's separate recipes. The 1.0.7 game assembly used for the asset survey has SHA-256 `87D95676A47E1F31361F7EF46D9E319F38A00DFEF46E77CA9768260D2C96CDE8`.

The server owns a narrow recipe derived from actual prefab types and the mod’s size/name table. It accepts a revision-matched, accessible, sold, empty container in reach, on shore or on a simulated deck. The player must hold a sold native knife (#370–372). It will not consume unpaid/mission items, contained or nailed items, open handovers, or a crate with an actual child. Other clients do not need the mod to see the resulting native wood. No client-supplied output price, owner, prefab choice or position is authoritative.

| Pieces of native firewood #71 | Qualified source prefab IDs |
|---|---|
| 2 | 131, 311, 313, 315, 317, 319, 373, 386–389 |
| 4 | 2, 19, 104, 108, 207–211, 214, 216 |
| 6 | 1, 3, 4, 6–16, 18, 206, 224, 228 |
| 8 | 17 |

All 41 types above are identifiable as empty containers. The liquid group (#10–13, #206, #228) uses native bottle health; the other rows use native amount. Ambiguous generic freight and loose wood are not qualified as containers. An intact stove-fuel prefab at #71 with native health/amount 0/0 is required on the submitting client. A single transaction consumes the source and grants the exact sold wood count, relative offsets, quarter-turn rotation and original personal/crew/public access. Success or a retry returns stable IDs. The source remains intact if the authoritative checks fail.

A successful cut fences the existing mod-world ledger and its `RKW1` extension (durable unsigned bit 31) before writing an effect; ordinary refusals do not require `RKW1`. The signed historical portable JSON format is unchanged and intentionally refuses these worlds before creating an output file. Use a full World Pack. A server without `RKW1` refuses startup before replay; native Save and stop may retain vanilla wood, not the co-op transaction receipt.

## Headless checks

* RuntimeSmoke: `--only=Better Fishing` and `--only=RadRefinements`. Optional release-contract checks read actual files from `SAILWINDCOOP_SMOKE_BF_172_DLL`, `SAILWINDCOOP_SMOKE_BF_172_BUNDLE`, `SAILWINDCOOP_SMOKE_RAD_110_DLL` and `SAILWINDCOOP_SMOKE_RAD_111_DLL`.
* WorldServerSmoke: `--only=qualified native fitted lure`, `--only=1.10.0 native knife`, `--only=Storage: complete optional markers`. Set `SAILWIND_RAD_KNIFE_BASELINE_DLL` to an independently built pre-RKW1 server to run the old-binary startup and non-mutation controls.
* No Unity acceptance is claimed: visible hand restoration, knife feel, and physics on moving decks still need in-game verification.
