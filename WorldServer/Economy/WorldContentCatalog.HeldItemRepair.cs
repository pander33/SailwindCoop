using System;
using System.Collections.Generic;
using System.Globalization;
using SailwindCoop.Net;
using Wire = SailwindCoop.Net.ModWorldOperationWire;

namespace SailwindCoop.WorldServer
{
    internal sealed partial class WorldContentCatalog
    {
        // A data-only opt-in in the existing operator-pinned catalog, not executable mod code.
        // The only effect this revision can elect is restoration of an already owned, damaged,
        // catalogued single item. It is not a shop offer or an alternative native item source.
        internal sealed class HeldItemRepair
        {
            // World Content purchases publish Health = 1f (including SingleItem), not 100.
            private const float FullHealth = 1f;
            private readonly int _prefab, _region, _price;
            internal readonly string FingerprintRow;

            internal HeldItemRepair(Product product, int region, int price)
            {
                _prefab = product.Box; _region = region; _price = price;
                FingerprintRow = string.Format(CultureInfo.InvariantCulture,
                    "@repair-held-item-v1|{0}|{1}|{2}", product.Key, region, price);
            }

            internal Wire.Request Build(ModWorldRecipeContext c)
            {
                if (c.ToConsume.Length != 0 || c.ToUpdate.Length != 1) return null;
                var item = c.ToUpdate[0];
                if (item == null || item.PrefabIndex != _prefab || !item.IsSold ||
                    !(item.Health >= 0 && item.Health < FullHealth) || item.MissionIndex >= 0 ||
                    item.HolderPlayerId != c.Player.PlayerId) return null;
                bool owned = item.AccessMode == ItemAccessMode.Personal && item.OwnerPlayerId == c.Player.PlayerId ||
                    item.AccessMode == ItemAccessMode.Crew && item.OwnerCrewId != Guid.Empty && item.OwnerCrewId == c.Player.CrewId;
                if (!owned) return null;
                if (item.Placement != ItemPlacementKind.PlayerHand &&
                    (item.Placement != ItemPlacementKind.PlayerBelt ||
                     c.Player.BeltItemIds == null || item.SlotKey >= c.Player.BeltItemIds.Length ||
                     c.Player.BeltItemIds[item.SlotKey] != item.ItemId)) return null;

                return new Wire.Request
                {
                    Id = c.RequestId, ChargeRegion = _region, ChargeAmount = _price,
                    Updated = new[] { new Wire.Item { Id = item.ItemId, Health = FullHealth } }
                };
            }
        }

        private static HeldItemRepair ReadHeldItemRepair(Dictionary<string,object> row, Dictionary<string,Product> products)
        {
            if (!row.TryGetValue("worldOperation", out var raw)) return null;
            var spec = raw as Dictionary<string,object>;
            Require(spec != null && spec.Count == 4 && spec.ContainsKey("kind") && spec.ContainsKey("product") &&
                spec.ContainsKey("currency") && spec.ContainsKey("price") &&
                string.Equals(SimpleJson.GetString(spec, "kind", ""), "repair-held-item-v1", StringComparison.Ordinal),
                "invalid worldOperation; expected a complete repair-held-item-v1 recipe");
            string key = Key(spec, "product");
            Require(products.TryGetValue(key, out var item) && item.Kind == ProductKind.SingleItem && item.Box == item.Unit,
                "repair requires a single-item product owned by this package");
            return new HeldItemRepair(item, Integer(spec,"currency",0,3), Integer(spec,"price",1,10000000));
        }
    }
}
