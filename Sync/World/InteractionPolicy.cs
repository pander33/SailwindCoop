using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>How a given interaction should be treated in co-op.</summary>
    public enum InteractPolicy
    {
        /// <summary>Shared ship state — forward to the host, which replays it (default for deck controls).</summary>
        Shared,
        /// <summary>A physical item; use/consume requires an explicit domain result, not generic button replay.</summary>
        Item,
        /// <summary>Personal/UI — settings, menus, zoom, personal map. Never synced; works locally only.</summary>
        Local,
        /// <summary>Sleep/time and world save entries blocked on the client until a dedicated request path exists.</summary>
        HostOnly,
    }

    /// <summary>
    /// Classifies a <see cref="GoPointerButton"/> into a co-op policy by its concrete type
    /// (see <c>PLAN_SYNC.md</c>). Without this the interaction layer would blindly forward
    /// any button that happens to be a child of the boat — including personal UI and
    /// host-world actions. Unknown deck controls default to <see cref="InteractPolicy.Shared"/>,
    /// which is correct for the vast majority of ship mechanisms; the personal and host-world
    /// types are enumerated explicitly below.
    /// </summary>
    public static class InteractionPolicy
    {
        // These actions modify the shared world and run only on the host.
        private static readonly System.Collections.Generic.HashSet<string> HostOnly =
            new System.Collections.Generic.HashSet<string>
            {
                // save
                "GPButtonAutosaveToggle",
            };

        // Personal / interface — must never be replicated (each player keeps their own).
        private static readonly System.Collections.Generic.HashSet<string> Local =
            new System.Collections.Generic.HashSet<string>
            {
                "GPButtonAntiAliasing", "GPButtonBloomIntensity", "GPButtonLightQuality", "GPButtonScreenResolution",
                "GPButtonResolutionUI", "GPButtonWindowMode", "GPButtonTargetFramerate",
                "GPButtonKeybinding", "GPButtonResetKeybindings", "GPButtonSliderVolume",
                "GPButtonSettingsCheckbo", "GPButtonInterface", "GPButtonExtraMenus",
                "GPButtonControlToggle", "GPButtonLogMode", "GPButtonDayLogDay",
                "GPButtonMapZoom", "StartMenuButton", "GPButtonInventorySlot",
                "MouseoverTextTrigger",
                // Personal economy (local money model): each player buys/sells/exchanges against their own
                // wallet locally — these UI buttons must work on the client, not be blocked. Only the item
                // consequence of a buy/sell is shared (ShopPatches → ItemSync handoff/despawn).
                "GPButtonBuyItem", "EconomyUIButton", "CurrencyExchangeUIButton",
                "CurrencySwitchButton", "TradeReceiptsUIButton",
                // crate inventory withdraw/insert button: a LOCAL UI button; the resulting
                // CrateInventory.Insert/WithdrawItem is mediated to the host by ItemSync's crate relay.
                "CrateInventoryButton",
                // cargo UI: hire-transport / page-nav / withdraw buttons are LOCAL UI; the wallet ops in
                // CargoCarrier.Insert/WithdrawItem are mediated to the host by ItemSync's cargo relay.
                "CargoCarrierButton", "CargoStorageUIButton",
                // mission scroll: opening/browsing/paging is local UI; accepting/abandoning is mediated to
                // the host at the PlayerMissions.AcceptMission/AbandonMission choke points (MissionPatches).
                "GPButtonPortMissions", "GPButtonListedMission", "GPButtonSetMission",
                "GPButtonMissionListBack", "GPButtonMissionListPage", "GPButtonMissionListWorld",
                // shipyard: browsing/buying is local UI; the boat is bought with the buyer's own wallet and
                // the purchase (extraSetting) is replicated to the peer by ShipyardPatches → ShipyardSync.
                "ShipyardButton", "ShipyardDocuments", "GPButtonPurchaseBoat",
                // player movement only; the resulting player pose is already local/player-sync
                "BoatLadder", "GPButtonRatlines",
                // island house door: the click stays local; the resulting open/closed target is
                // carried by HouseDoorSync, not by generic button replay.
                "GPButtonHouseDoor",
                // TentandPlank deck tarp knot: handled by TentandPlankCompat; keeping it out of
                // Shared avoids shifting deck-button indices and breaking BoatLayout.Hash.
                "TarpKnot",
                // HMS Leopard custom ship/cutter buttons: handled by LeopardCompat.
                "LeopardBellInteract", "CannonController", "CarriageController",
                "CutterController", "CutterRopeController", "OarController",
                // Better Stoves custom doors and parts: handled by BetterStovesDoorCompat / item placement.
                "HearthDoorLeaf", "HearthOvenDoor", "HearthOvenMouth", "GRPart",
                // Vittles local UI and dedicated-sync buttons: handled locally or via VittlesCompat.
                "VittlesButton", "CoopHatch", "MillButton",
                // Dizzy.Clothesline clotheslines: handled via ClotheslineCompat.
                "ClotheslineLine",
                // Better Ports ladders: local player climb only.
                "PortLadder",
                // Shipyard Expansion ladders: they move the local player; replayed, they would move the bubble leader.
                "NANDLadder",
                // Sailwind Radio physical controls: handled via RadioSync guest events / RadioCompat.
                "RadioPowerButton", "RadioActionButton", "RadioVolumeKnob",
                // Custom Paintings 3D picker UI: personal UI only.
                "MenuButton",
                // Voyage Recorder local voyage/race board UI: personal UI only.
                "BoardButton", "CapitalBoardButton",
            };

        // PickupableItems that are actually shared ship mechanisms handled by a dedicated sync
        // (so they're treated as their own thing, not the generic item/forward path). Mooring
        // ropes are driven by MooringSync; nothing else qualifies yet.
        private static readonly System.Collections.Generic.HashSet<string> SharedPickupable =
            new System.Collections.Generic.HashSet<string>();

        internal static bool IsHostOnlyType(string typeName) => HostOnly.Contains(typeName);
        internal static bool IsLocalTypeName(string typeName) => !string.IsNullOrEmpty(typeName) && Local.Contains(typeName);
        internal static bool IsSleepInput(GoPointerButton button) => button is GPButtonBed ||
            button is GPButtonTavernSleep || button is GPButtonOnsenEntrance || button is ShipItemBed;

        public static InteractPolicy Classify(GoPointerButton btn)
        {
            if (btn == null) return InteractPolicy.Local;
            string n = btn.GetType().Name;

            if (IsSleepInput(btn)) return InteractPolicy.Local;
            // Mooring points: MooringSync carries what happens at them, and their OnActivate does
            // nothing. Matters for the ones other mods put on boats (Towable Boats' TowingCleat):
            // as deck controls they would take button indices, which differ with that mod's settings.
            if (btn is GPButtonDockMooring) return InteractPolicy.Local;
            // HMS Leopard gunports are vanilla GPButtonTrapdoors with recursive group/cannon logic
            // handled by LeopardCompat; keep them out of generic hatch sync.
            if (btn is GPButtonTrapdoor && btn.name != null &&
                btn.name.IndexOf("gunport", System.StringComparison.OrdinalIgnoreCase) >= 0)
                return InteractPolicy.Local;
            if (IsHostOnlyType(n)) return InteractPolicy.HostOnly;
            if (Local.Contains(n)) return InteractPolicy.Local;
            if (SharedPickupable.Contains(n)) return InteractPolicy.Shared;
            if (btn is PickupableItem) return InteractPolicy.Item;   // generic item — P3
            return InteractPolicy.Shared;                            // deck control
        }
    }
}
