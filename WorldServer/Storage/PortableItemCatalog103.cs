namespace SailwindCoop.WorldServer
{
    // Transfer-only identity check, NOT a trade, belt, or network admission policy.
    // Steam 27456040: level24 PrefabsDirectory.directory, SaveablePrefab.prefabIndex
    // equal to the slot, and one concrete ShipItem on the root. 306 of 390 slots.
    // Aliases 59 -> 56 and 169 -> 282 are intentionally not remapped.
    internal static class PortableItemCatalog103
    {
        internal static bool IsCrate(int id) => ItemType(id) == "ShipItemCrate";

        // Only these stock entries also carry Good; ordinary equipment is not cargo.
        internal static bool IsMissionGood(int id) =>
            (id >= 1 && id <= 30) || (id >= 201 && id <= 234 && id != 215);

        internal static string ItemType(int id) => id switch
        {
            >= 1 and <= 4 or >= 6 and <= 9 or >= 14 and <= 19 or 104 or 108 or 131 or >= 207 and <= 211 or 213 or 214 or
                216 or 224 or 311 or 313 or 315 or 317 or 319 => "ShipItemCrate",
            5 or >= 20 and <= 30 or >= 64 and <= 69 or >= 72 and <= 78 or 109 or >= 120 and <= 129 or 137 or 138 or 180 or
                >= 185 and <= 187 or >= 190 and <= 196 or >= 201 and <= 205 or 212 or >= 217 and <= 223 or
                >= 225 and <= 227 or >= 229 and <= 232 or 234 or >= 240 and <= 263 or 280 or 281 or 330 or 331 or
                >= 374 and <= 376 or 381 => "ShipItem",
            >= 10 and <= 13 or 40 or >= 55 and <= 58 or 70 or >= 100 and <= 103 or 206 or 228 => "ShipItemBottle",
            >= 31 and <= 39 or >= 41 and <= 46 or >= 48 and <= 54 or >= 140 and <= 155 or
                >= 342 and <= 369 => "ShipItemFood",
            >= 60 and <= 63 => "ShipItemBed",
            71 or 282 or 283 => "ShipItemStoveFuel",
            79 => "ShipItemLampHook",
            >= 80 and <= 86 => "ShipItemCompass",
            90 => "ShipItemQuadrant",
            91 or 380 => "ShipItemScroll",
            92 or 93 => "ShipItemChipLog",
            94 => "ShipItemBroom",
            95 => "ShipItemFishingRod",
            96 or 97 => "ShipItemElixir",
            98 => "ShipItemRandomElixir",
            99 => "ShipItemFishingHook",
            >= 105 and <= 107 or >= 377 and <= 379 => "ShipItemStove",
            >= 110 and <= 114 or 133 or 134 => "ShipItemLight",
            >= 115 and <= 119 or 139 or 165 => "ShipItemFoldable",
            130 or 132 => "ShipItemLanternFuel",
            135 or 136 => "ShipItemHangable",
            156 or 157 => "ShipItemSoup",
            158 => "ShipItemAxe",
            159 => "ShipItemHammer",
            >= 160 and <= 162 => "ShipItemSpyglass",
            163 or 164 => "ShipItemTotem",
            166 => "ShipItemOakum",
            167 => "ShipItemInkSet",
            168 => "ShipItemOar",
            >= 170 and <= 172 => "ShipItemClock",
            233 or 385 => "ShipItemSalt",
            >= 300 and <= 302 => "ShipItemPipe",
            310 or 312 or 314 or 316 or 318 => "ShipItemTobacco",
            >= 320 and <= 324 => "ShipItemTobaccoPack",
            >= 370 and <= 372 => "ShipItemKnife",
            373 or >= 386 and <= 389 => "ShipItemTea",
            >= 382 and <= 384 => "ShipItemKettle",
            _ => null,
        };
    }
}
