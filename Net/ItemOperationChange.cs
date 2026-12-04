using System;
using System.IO;
using LiteNetLib.Utils;

namespace SailwindCoop.Net
{
    [Flags]
    public enum ItemOperationFields : uint
    {
        None = 0,
        Amount = 1u << 0,
        Health = 1u << 1,
        Sold = 1u << 2,
        Nailed = 1u << 3,
        LightOn = 1u << 4,
        Crate = 1u << 5,
        Cargo = 1u << 6,
        Smoked = 1u << 7,
        Salted = 1u << 8,
        InWater = 1u << 9,
        CookBinding = 1u << 10,
        Water = 1u << 11,
        Energy = 1u << 12,
        UncookedEnergy = 1u << 13,
        Vitamins = 1u << 14,
        Protein = 1u << 15,
        SoupSalted = 1u << 16,
        TeaAmount = 1u << 17,
        CookedTeaAmount = 1u << 18,
        TeaType = 1u << 19,
        FuelLit = 1u << 20,
        FuelInserted = 1u << 21,
        FuelStove = 1u << 22,
        TotemSpent = 1u << 23,
        SoupDrink = 1u << 24,
        LampFuel = 1u << 25,
        ReplaceCandle = 1u << 26,
        SoupIngredient = 1u << 27,
        AmountSpent = 1u << 28,
        MugHeat = 1u << 29,
    }

    /// <summary>A change to an existing item. Values are carried only for the selected fields.</summary>
    public sealed class ItemOperationChange
    {
        private const uint KnownFields = (1u << 30) - 1;
        internal const ItemOperationFields DetailsFields = ItemOperationFields.Smoked |
            ItemOperationFields.Salted |
            ItemOperationFields.InWater |
            ItemOperationFields.CookBinding |
            ItemOperationFields.Water |
            ItemOperationFields.Energy |
            ItemOperationFields.UncookedEnergy |
            ItemOperationFields.Vitamins |
            ItemOperationFields.Protein |
            ItemOperationFields.SoupSalted |
            ItemOperationFields.TeaAmount |
            ItemOperationFields.CookedTeaAmount |
            ItemOperationFields.TeaType |
            ItemOperationFields.FuelLit |
            ItemOperationFields.FuelInserted |
            ItemOperationFields.FuelStove |
            ItemOperationFields.TotemSpent |
            ItemOperationFields.SoupDrink | ItemOperationFields.SoupIngredient |
            ItemOperationFields.MugHeat;
        public ItemOperationFields Fields;
        public ItemStateMsg Values = new ItemStateMsg();
        public int OilSourceId, OilSourcePrefab;
        public int IngredientId, IngredientPrefab;
        public int SaltTargetId, SaltTargetPrefab;
        internal bool Has(ItemOperationFields fields) => (Fields & fields) != 0;

        internal void Serialize(NetDataWriter writer)
        {
            writer.Put(Values.InstanceId);
            writer.Put(Values.PrefabIndex);
            writer.Put((uint)Fields);
            if (Has(ItemOperationFields.Amount))
                writer.Put(Values.Amount);
            if (Has(ItemOperationFields.Health))
                writer.Put(Values.Health);
            if (Has(ItemOperationFields.Sold))
                writer.Put(Values.Sold);
            if (Has(ItemOperationFields.Nailed))
                writer.Put(Values.Nailed);
            if (Has(ItemOperationFields.LightOn))
                writer.Put(Values.LightOn);
            if (Has(ItemOperationFields.Crate))
                writer.Put(Values.CrateId);
            if (Has(ItemOperationFields.Cargo))
                writer.Put(Values.CargoPort);
            if (Has(ItemOperationFields.Smoked))
                writer.Put(Values.Details.Smoked);
            if (Has(ItemOperationFields.Salted))
                writer.Put(Values.Details.Salted);
            if (Has(ItemOperationFields.InWater))
                writer.Put(Values.Details.InWater);
            if (Has(ItemOperationFields.CookBinding))
            {
                writer.Put(Values.Details.CookStoveId);
                writer.Put(Values.Details.CookSlot);
            }
            if (Has(ItemOperationFields.Water))
                writer.Put(Values.Details.Water);
            if (Has(ItemOperationFields.Energy))
                writer.Put(Values.Details.Energy);
            if (Has(ItemOperationFields.UncookedEnergy))
                writer.Put(Values.Details.UncookedEnergy);
            if (Has(ItemOperationFields.Vitamins))
                writer.Put(Values.Details.Vitamins);
            if (Has(ItemOperationFields.Protein))
                writer.Put(Values.Details.Protein);
            if (Has(ItemOperationFields.SoupSalted))
                writer.Put(Values.Details.SoupSalted);
            if (Has(ItemOperationFields.TeaAmount))
                writer.Put(Values.Details.TeaAmount);
            if (Has(ItemOperationFields.CookedTeaAmount))
                writer.Put(Values.Details.CookedTeaAmount);
            if (Has(ItemOperationFields.TeaType))
                writer.Put(Values.Details.TeaType);
            if (Has(ItemOperationFields.FuelLit))
                writer.Put(Values.Details.FuelLit);
            if (Has(ItemOperationFields.FuelInserted))
                writer.Put(Values.Details.FuelInserted);
            if (Has(ItemOperationFields.FuelStove))
                writer.Put(Values.Details.FuelStoveId);
            if (Has(ItemOperationFields.TotemSpent))
                writer.Put(Values.Details.TotemSpent);
            if (Has(ItemOperationFields.SoupDrink))
                writer.Put(Values.Details.Water);
            if (Has(ItemOperationFields.LampFuel))
            {
                writer.Put(Values.Health);
                writer.Put(OilSourceId);
                writer.Put(OilSourcePrefab);
            }
            if (Has(ItemOperationFields.SoupIngredient))
            {
                writer.Put(IngredientId);
                writer.Put(IngredientPrefab);
            }
            if (Has(ItemOperationFields.AmountSpent))
            {
                writer.Put(Values.Amount);
                writer.Put(SaltTargetId);
                writer.Put(SaltTargetPrefab);
            }
            if (Has(ItemOperationFields.MugHeat))
                writer.Put(Values.Details.MugHeat);
        }

        internal void Deserialize(NetDataReader reader)
        {
            Values.InstanceId = reader.GetInt();
            Values.PrefabIndex = reader.GetInt();
            Fields = (ItemOperationFields)reader.GetUInt();
            if (((uint)Fields & ~KnownFields) != 0)
                throw new InvalidDataException("unknown item operation fields");
            if ((Has(ItemOperationFields.SoupDrink) && Has(ItemOperationFields.Water | ItemOperationFields.Energy |
                    ItemOperationFields.UncookedEnergy | ItemOperationFields.Vitamins | ItemOperationFields.Protein)) ||
                (Has(ItemOperationFields.ReplaceCandle) && Has(ItemOperationFields.LampFuel | ItemOperationFields.Health)) ||
                (Has(ItemOperationFields.LampFuel) && Has(ItemOperationFields.Health)) ||
                (Has(ItemOperationFields.AmountSpent) && Has(ItemOperationFields.Amount)))
                throw new InvalidDataException("conflicting item operation effects");
            if (Has(ItemOperationFields.Amount))
                Values.Amount = reader.GetFloat();
            if (Has(ItemOperationFields.Health))
                Values.Health = reader.GetFloat();
            if (Has(ItemOperationFields.Sold))
                Values.Sold = reader.GetBool();
            if (Has(ItemOperationFields.Nailed))
                Values.Nailed = reader.GetBool();
            if (Has(ItemOperationFields.LightOn))
                Values.LightOn = reader.GetBool();
            if (Has(ItemOperationFields.Crate))
                Values.CrateId = reader.GetInt();
            if (Has(ItemOperationFields.Cargo))
                Values.CargoPort = reader.GetInt();
            if (Has(ItemOperationFields.Smoked))
                Values.Details.Smoked = reader.GetFloat();
            if (Has(ItemOperationFields.Salted))
                Values.Details.Salted = reader.GetFloat();
            if (Has(ItemOperationFields.InWater))
                Values.Details.InWater = reader.GetBool();
            if (Has(ItemOperationFields.CookBinding))
            {
                Values.Details.CookStoveId = reader.GetInt();
                Values.Details.CookSlot = reader.GetInt();
            }
            if (Has(ItemOperationFields.Water))
                Values.Details.Water = reader.GetFloat();
            if (Has(ItemOperationFields.Energy))
                Values.Details.Energy = reader.GetFloat();
            if (Has(ItemOperationFields.UncookedEnergy))
                Values.Details.UncookedEnergy = reader.GetFloat();
            if (Has(ItemOperationFields.Vitamins))
                Values.Details.Vitamins = reader.GetFloat();
            if (Has(ItemOperationFields.Protein))
                Values.Details.Protein = reader.GetFloat();
            if (Has(ItemOperationFields.SoupSalted))
                Values.Details.SoupSalted = reader.GetFloat();
            if (Has(ItemOperationFields.TeaAmount))
                Values.Details.TeaAmount = reader.GetFloat();
            if (Has(ItemOperationFields.CookedTeaAmount))
                Values.Details.CookedTeaAmount = reader.GetFloat();
            if (Has(ItemOperationFields.TeaType))
                Values.Details.TeaType = reader.GetInt();
            if (Has(ItemOperationFields.FuelLit))
                Values.Details.FuelLit = reader.GetBool();
            if (Has(ItemOperationFields.FuelInserted))
                Values.Details.FuelInserted = reader.GetBool();
            if (Has(ItemOperationFields.FuelStove))
                Values.Details.FuelStoveId = reader.GetInt();
            if (Has(ItemOperationFields.TotemSpent))
                Values.Details.TotemSpent = reader.GetBool();
            if (Has(ItemOperationFields.SoupDrink))
                Values.Details.Water = reader.GetFloat();
            if (Has(ItemOperationFields.LampFuel))
            {
                Values.Health = reader.GetFloat();
                OilSourceId = reader.GetInt();
                OilSourcePrefab = reader.GetInt();
            }
            if (Has(ItemOperationFields.SoupIngredient))
            {
                IngredientId = reader.GetInt();
                IngredientPrefab = reader.GetInt();
            }
            if (Has(ItemOperationFields.AmountSpent))
            {
                Values.Amount = reader.GetFloat();
                SaltTargetId = reader.GetInt();
                SaltTargetPrefab = reader.GetInt();
            }
            if (Has(ItemOperationFields.MugHeat))
            {
                float heat = reader.GetFloat();
                if (float.IsNaN(heat) || float.IsInfinity(heat))
                    throw new InvalidDataException("Invalid mug heat.");
                Values.Details.MugHeat = heat;
            }
        }

        internal static ItemOperationChange Between(ItemStateMsg before, ItemStateMsg after)
        {
            var change = new ItemOperationChange();
            var values = change.Values;
            values.InstanceId = after.InstanceId;
            values.PrefabIndex = after.PrefabIndex;
            if (!before.Amount.Equals(after.Amount))
            {
                change.Fields |= ItemOperationFields.Amount;
                values.Amount = after.Amount;
            }
            if (!before.Health.Equals(after.Health))
            {
                change.Fields |= ItemOperationFields.Health;
                values.Health = after.Health;
            }
            if (!before.Sold.Equals(after.Sold))
            {
                change.Fields |= ItemOperationFields.Sold;
                values.Sold = after.Sold;
            }
            if (!before.Nailed.Equals(after.Nailed))
            {
                change.Fields |= ItemOperationFields.Nailed;
                values.Nailed = after.Nailed;
            }
            if (!before.LightOn.Equals(after.LightOn))
            {
                change.Fields |= ItemOperationFields.LightOn;
                values.LightOn = after.LightOn;
            }
            if (!before.CrateId.Equals(after.CrateId))
            {
                change.Fields |= ItemOperationFields.Crate;
                values.CrateId = after.CrateId;
            }
            if (!before.CargoPort.Equals(after.CargoPort))
            {
                change.Fields |= ItemOperationFields.Cargo;
                values.CargoPort = after.CargoPort;
            }
            if (!before.Details.Smoked.Equals(after.Details.Smoked))
            {
                change.Fields |= ItemOperationFields.Smoked;
                values.Details.Smoked = after.Details.Smoked;
            }
            if (!before.Details.Salted.Equals(after.Details.Salted))
            {
                change.Fields |= ItemOperationFields.Salted;
                values.Details.Salted = after.Details.Salted;
            }
            if (!before.Details.InWater.Equals(after.Details.InWater))
            {
                change.Fields |= ItemOperationFields.InWater;
                values.Details.InWater = after.Details.InWater;
            }
            if (!before.Details.CookStoveId.Equals(after.Details.CookStoveId) || !before.Details.CookSlot.Equals(after.Details.CookSlot))
            {
                change.Fields |= ItemOperationFields.CookBinding;
                values.Details.CookStoveId = after.Details.CookStoveId;
                values.Details.CookSlot = after.Details.CookSlot;
            }
            if (!before.Details.Water.Equals(after.Details.Water))
            {
                change.Fields |= ItemOperationFields.Water;
                values.Details.Water = after.Details.Water - before.Details.Water;
            }
            if (!before.Details.Energy.Equals(after.Details.Energy))
            {
                change.Fields |= ItemOperationFields.Energy;
                values.Details.Energy = after.Details.Energy - before.Details.Energy;
            }
            if (!before.Details.UncookedEnergy.Equals(after.Details.UncookedEnergy))
            {
                change.Fields |= ItemOperationFields.UncookedEnergy;
                values.Details.UncookedEnergy = after.Details.UncookedEnergy - before.Details.UncookedEnergy;
            }
            if (!before.Details.Vitamins.Equals(after.Details.Vitamins))
            {
                change.Fields |= ItemOperationFields.Vitamins;
                values.Details.Vitamins = after.Details.Vitamins - before.Details.Vitamins;
            }
            if (!before.Details.Protein.Equals(after.Details.Protein))
            {
                change.Fields |= ItemOperationFields.Protein;
                values.Details.Protein = after.Details.Protein - before.Details.Protein;
            }
            if (!before.Details.SoupSalted.Equals(after.Details.SoupSalted))
            {
                change.Fields |= ItemOperationFields.SoupSalted;
                values.Details.SoupSalted = after.Details.SoupSalted - before.Details.SoupSalted;
            }
            if (!before.Details.TeaAmount.Equals(after.Details.TeaAmount))
            {
                change.Fields |= ItemOperationFields.TeaAmount;
                values.Details.TeaAmount = after.Details.TeaAmount - before.Details.TeaAmount;
            }
            if (!before.Details.CookedTeaAmount.Equals(after.Details.CookedTeaAmount))
            {
                change.Fields |= ItemOperationFields.CookedTeaAmount;
                values.Details.CookedTeaAmount = after.Details.CookedTeaAmount - before.Details.CookedTeaAmount;
            }
            if (!before.Details.TeaType.Equals(after.Details.TeaType))
            {
                change.Fields |= ItemOperationFields.TeaType;
                values.Details.TeaType = after.Details.TeaType;
            }
            if (!before.Details.FuelLit.Equals(after.Details.FuelLit))
            {
                change.Fields |= ItemOperationFields.FuelLit;
                values.Details.FuelLit = after.Details.FuelLit;
            }
            if (before.Details.FuelInserted != after.Details.FuelInserted ||
                before.Details.FuelStoveId != after.Details.FuelStoveId)
            {
                change.Fields |= ItemOperationFields.FuelInserted | ItemOperationFields.FuelStove;
                values.Details.FuelInserted = after.Details.FuelInserted;
                values.Details.FuelStoveId = after.Details.FuelStoveId;
            }
            if (!before.Details.TotemSpent.Equals(after.Details.TotemSpent))
            {
                change.Fields |= ItemOperationFields.TotemSpent;
                values.Details.TotemSpent = after.Details.TotemSpent;
            }
            if (!before.Details.MugHeat.Equals(after.Details.MugHeat))
            {
                change.Fields |= ItemOperationFields.MugHeat;
                values.Details.MugHeat = after.Details.MugHeat;
            }
            return change;
        }

        internal void Merge(ItemStateMsg target)
        {
            if (Has(ItemOperationFields.AmountSpent))
                target.Amount -= Math.Min(Math.Max(0f, target.Amount), Math.Max(0f, Values.Amount));
            if (Has(ItemOperationFields.Amount))
                target.Amount = Values.Amount;
            if (Has(ItemOperationFields.Health))
                target.Health = Values.Health;
            if (Has(ItemOperationFields.Sold))
                target.Sold = Values.Sold;
            if (Has(ItemOperationFields.Nailed))
                target.Nailed = Values.Nailed;
            if (Has(ItemOperationFields.LightOn))
                target.LightOn = Values.LightOn;
            if (Has(ItemOperationFields.Crate))
                target.CrateId = Values.CrateId;
            if (Has(ItemOperationFields.Cargo))
                target.CargoPort = Values.CargoPort;
            if (Has(ItemOperationFields.Smoked))
                target.Details.Smoked = Values.Details.Smoked;
            if (Has(ItemOperationFields.Salted))
                target.Details.Salted = Values.Details.Salted;
            if (Has(ItemOperationFields.InWater))
                target.Details.InWater = Values.Details.InWater;
            if (Has(ItemOperationFields.CookBinding))
            {
                target.Details.CookStoveId = Values.Details.CookStoveId;
                target.Details.CookSlot = Values.Details.CookSlot;
            }
            if (Has(ItemOperationFields.Water))
                target.Details.Water += Values.Details.Water;
            if (Has(ItemOperationFields.Energy))
                target.Details.Energy += Values.Details.Energy;
            if (Has(ItemOperationFields.UncookedEnergy))
                target.Details.UncookedEnergy += Values.Details.UncookedEnergy;
            if (Has(ItemOperationFields.Vitamins))
                target.Details.Vitamins += Values.Details.Vitamins;
            if (Has(ItemOperationFields.Protein))
                target.Details.Protein += Values.Details.Protein;
            if (Has(ItemOperationFields.SoupSalted))
                target.Details.SoupSalted += Values.Details.SoupSalted;
            if (Has(ItemOperationFields.TeaAmount))
                target.Details.TeaAmount += Values.Details.TeaAmount;
            if (Has(ItemOperationFields.CookedTeaAmount))
                target.Details.CookedTeaAmount += Values.Details.CookedTeaAmount;
            if (Has(ItemOperationFields.TeaType))
                target.Details.TeaType = Values.Details.TeaType;
            if (Has(ItemOperationFields.FuelLit))
                target.Details.FuelLit = Values.Details.FuelLit;
            if (Has(ItemOperationFields.FuelInserted))
                target.Details.FuelInserted = Values.Details.FuelInserted;
            if (Has(ItemOperationFields.FuelStove))
                target.Details.FuelStoveId = Values.Details.FuelStoveId;
            if (Has(ItemOperationFields.TotemSpent))
                target.Details.TotemSpent = Values.Details.TotemSpent;
            if (Has(ItemOperationFields.MugHeat))
                target.Details.MugHeat = Values.Details.MugHeat;
            if (Has(ItemOperationFields.SoupDrink) && target.Details.Water > 0f)
            {
                var soup = target.Details;
                float removed = Math.Min(soup.Water, Values.Details.Water);
                float fraction = removed / soup.Water;
                float energy = soup.Energy * fraction;
                float uncooked = soup.UncookedEnergy * fraction;
                soup.Water -= removed;
                soup.Energy -= energy;
                soup.UncookedEnergy -= uncooked;
                soup.Vitamins -= soup.Vitamins * fraction;
                soup.Protein -= soup.Protein * fraction;
                soup.SoupSpoiled -= (energy + uncooked) * soup.SoupSpoiled;
            }
        }
    }
}
