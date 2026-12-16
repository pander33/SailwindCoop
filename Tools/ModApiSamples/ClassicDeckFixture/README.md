# Classic Deck Fixture (first-party test sample)

This example adds a test command for a single **existing** near-deck item. It does not create items, ship models or touch any external mod. It tests the Classic P2P fixture API, not Dangerous Waters or any specific mod. No support for Dedicated is claimed by this sample; see the [separate Dedicated fixture API](../../../docs/mod-api/VESSEL-ITEM-FIXTURES.md).

## Try on a disposable Classic save

1. Build with `dotnet build Tools/ModApiSamples/ClassicDeckFixture/ClassicDeckFixture.csproj -c Release -p:GameDir="PATH_TO_SAILWIND"` from the repository root. Building just reads installed game references. The example uses the standalone C# 5 SDK source and does not install or include any game DLLs.
2. On separate **test** clients, use the same compatible SailwindCoop release and the same example DLL, from the sample's `bin/Release/net46` output. Set `PrefabIndex` in the example's BepInEx config to the known prefab slot of one ordinary non-cargo, non-container vanilla deck item. Zero disables the example; both players must use the same prefab. Use the actual shared item ID for `SharedItemId`; it is not the prefab slot. The example is disabled as an input on clients with `SharedItemId=0`.
3. Join the host's disposable world. Place the item on deck, get within six metres and press **F7**. The host checks both sender and item and returns a short-lived read ticket with the current revision. Press **F7** again within four seconds to confirm the displayed action. Without a compatible host reply nothing changes. The example never substitutes its own state or edits the guest copy locally.
4. Verify both players see the same fastening state; try changing the state between two players' confirmations. A stale ticket must fail. Move one actor to another vessel, pick the item up, or leave and reconnect before pressing again. The old ticket must not apply. Save normally **on the host** and reopen the same world to verify the fastening state. Classic doesn't migrate the authority to a different player when the host leaves.

A live in-game run isn't a result of the headless ticket/bridge tests. Use the steps above for Unity and player-to-player validation.
