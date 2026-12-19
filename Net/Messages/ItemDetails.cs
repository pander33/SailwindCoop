using System;
using System.IO;
using LiteNetLib.Utils;
namespace SailwindCoop.Net
{
    /// <summary>Typed recipe/component state. No Unity object references travel on the wire.</summary>
    public sealed class ItemDetails : IEquatable<ItemDetails>
    {
        public bool HasFood;
        public float Dried;
        public float Smoked;
        public float Salted;
        public float Spoiled;
        public bool InWater;
        public bool HasCookable;
        public float CookHeat;
        public int CookStoveId;
        public int CookSlot = -1;
        public byte RecipeKind;
        public float Water;
        public float Energy;
        public float UncookedEnergy;
        public float Vitamins;
        public float Protein;
        public float SoupSpoiled;
        public float SoupSalted;
        public float TeaAmount;
        public float CookedTeaAmount;
        public int TeaType;
        public bool HasStove;
        public float StoveHeat;
        public bool HasFuel;
        public bool FuelLit;
        public bool FuelInserted;
        public int FuelStoveId;
        public bool HasPipe;
        public float PipeHeat;
        public bool HasClock, ClockOpen, HasQuadrant, QuadrantInspect, HasScroll, ScrollOpen, HasTotem, TotemSpent;
        public int ScrollPage;
        public bool HasSpyglass, SpyglassLowered;
        public float SpyglassZoom;
        public bool HasMug;
        public float MugHeat;
        // null = ordinary item, empty = hammock taken down, otherwise the native hanging record.
        internal const int MaxHammockLength = 512;
        public string Hammock;
        internal const int MaxVittlesData = 8192;
        internal byte[] Vittles;
        internal byte OvenDoor;
        // Shared by native-water fencing and persistence: callers must not
        // accept a recipe's Water scalar if the rest of that recipe cannot load.
        internal bool HasFiniteRecipeFields()
        {
            if (!Finite(Water)) return false;
            if (RecipeKind == 1)
                return Finite(Energy) && Finite(UncookedEnergy) && Finite(SoupSpoiled) &&
                    Finite(SoupSalted) && Finite(Vitamins) && Finite(Protein);
            return RecipeKind == 2 && Finite(TeaAmount) && Finite(CookedTeaAmount);
        }

        private static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);

        public void Reset()
        {
            HasFood = false; Dried = Smoked = Salted = Spoiled = 0f; InWater = false;
            HasCookable = false; CookHeat = 0f; CookStoveId = 0; CookSlot = -1;
            RecipeKind = 0; Water = Energy = UncookedEnergy = Vitamins = Protein = SoupSpoiled = SoupSalted = 0f;
            TeaAmount = CookedTeaAmount = 0f; TeaType = 0;
            HasStove = false; StoveHeat = 0f;
            HasFuel = false; FuelLit = FuelInserted = false; FuelStoveId = 0;
            HasPipe = false; PipeHeat = 0f;
            HasClock = ClockOpen = HasQuadrant = QuadrantInspect = HasScroll = ScrollOpen = HasTotem = TotemSpent = false;
            ScrollPage = 0;
            HasSpyglass = SpyglassLowered = false;
            SpyglassZoom = 0f;
            HasMug = false;
            MugHeat = 0f;
            Hammock = null;
            Vittles = null;
            OvenDoor = 0;
        }
        public void Serialize(NetDataWriter w)
        {
            w.Put(HasFood);
            w.Put(Dried);
            w.Put(Smoked);
            w.Put(Salted);
            w.Put(Spoiled);
            w.Put(InWater);
            w.Put(HasCookable);
            w.Put(CookHeat);
            w.Put(CookStoveId);
            w.Put(CookSlot);
            w.Put(RecipeKind);
            w.Put(Water);
            w.Put(Energy);
            w.Put(UncookedEnergy);
            w.Put(Vitamins);
            w.Put(Protein);
            w.Put(SoupSpoiled);
            w.Put(SoupSalted);
            w.Put(TeaAmount);
            w.Put(CookedTeaAmount);
            w.Put(TeaType);
            w.Put(HasStove);
            w.Put(StoveHeat);
            w.Put(HasFuel);
            w.Put(FuelLit);
            w.Put(FuelInserted);
            w.Put(FuelStoveId);
            w.Put(HasPipe);
            w.Put(PipeHeat);
            w.Put(HasClock); w.Put(ClockOpen); w.Put(HasQuadrant); w.Put(QuadrantInspect);
            w.Put(HasScroll); w.Put(ScrollOpen); w.Put(ScrollPage); w.Put(HasTotem); w.Put(TotemSpent);
            w.Put(HasSpyglass); w.Put(SpyglassLowered); w.Put(SpyglassZoom);
            w.Put(HasMug); w.Put(MugHeat);
            w.Put(Hammock != null);
            if (Hammock != null)
            {
                if (Hammock.Length > MaxHammockLength) throw new InvalidDataException("Hammock state exceeds the size limit.");
                w.Put(Hammock);
            }
            int vittlesLength = Vittles?.Length ?? 0;
            if (vittlesLength > MaxVittlesData) throw new InvalidDataException("Vittles item state exceeds the size limit.");
            w.Put((ushort)vittlesLength);
            if (vittlesLength != 0) w.Put(Vittles, 0, vittlesLength);
            w.Put(OvenDoor);
        }
        public void Deserialize(NetDataReader r)
        {
            HasFood = r.GetBool();
            Dried = r.GetFloat();
            Smoked = r.GetFloat();
            Salted = r.GetFloat();
            Spoiled = r.GetFloat();
            InWater = r.GetBool();
            HasCookable = r.GetBool();
            CookHeat = r.GetFloat();
            CookStoveId = r.GetInt();
            CookSlot = r.GetInt();
            RecipeKind = r.GetByte();
            Water = r.GetFloat();
            Energy = r.GetFloat();
            UncookedEnergy = r.GetFloat();
            Vitamins = r.GetFloat();
            Protein = r.GetFloat();
            SoupSpoiled = r.GetFloat();
            SoupSalted = r.GetFloat();
            TeaAmount = r.GetFloat();
            CookedTeaAmount = r.GetFloat();
            TeaType = r.GetInt();
            HasStove = r.GetBool();
            StoveHeat = r.GetFloat();
            HasFuel = r.GetBool();
            FuelLit = r.GetBool();
            FuelInserted = r.GetBool();
            FuelStoveId = r.GetInt();
            HasPipe = r.GetBool();
            PipeHeat = r.GetFloat();
            HasClock = r.GetBool(); ClockOpen = r.GetBool(); HasQuadrant = r.GetBool(); QuadrantInspect = r.GetBool();
            HasScroll = r.GetBool(); ScrollOpen = r.GetBool(); ScrollPage = r.GetInt(); HasTotem = r.GetBool(); TotemSpent = r.GetBool();
            HasSpyglass = r.GetBool(); SpyglassLowered = r.GetBool(); SpyglassZoom = ReadFinite(r);
            HasMug = r.GetBool(); MugHeat = ReadFinite(r);
            Hammock = r.GetBool() ? ReadBoundedString(r, MaxHammockLength) : null;
            int vittlesLength = r.GetUShort();
            if (vittlesLength > MaxVittlesData || vittlesLength > r.AvailableBytes)
                throw new InvalidDataException("Invalid Vittles item state length.");
            Vittles = vittlesLength != 0 ? new byte[vittlesLength] : null;
            if (Vittles != null) r.GetBytes(Vittles, vittlesLength);
            OvenDoor = r.GetByte();
            if (OvenDoor > 2) throw new InvalidDataException("Invalid oven door state.");
        }

        private static float ReadFinite(NetDataReader r)
        {
            float v = r.GetFloat();
            if (float.IsNaN(v) || float.IsInfinity(v))
                throw new InvalidDataException("Non-finite item detail float.");
            return v;
        }

        private static string ReadBoundedString(NetDataReader r, int maxChars)
        {
            if (r.AvailableBytes < sizeof(ushort))
                throw new InvalidDataException("Truncated hammock string length.");
            int encoded = r.PeekUShort();
            if (encoded > 0)
            {
                int byteCount = encoded - 1;
                if (byteCount > r.AvailableBytes - sizeof(ushort) || byteCount > maxChars * 4)
                    throw new InvalidDataException("Hammock state exceeds the packet or size limit.");
            }
            string value = r.GetString();
            if (value.Length > maxChars)
                throw new InvalidDataException("Hammock state exceeds the size limit.");
            return value;
        }
        public static float ScaleSoupSpoiled(float ownSpoiled, float ownTotalEnergy, float incomingTotalEnergy)
        {
            float left = ownTotalEnergy - incomingTotalEnergy;
            return ownSpoiled * Math.Max(0f, 1f - Math.Max(0f, left));
        }

        /// <summary>The values only the host's world moves and no drop or hand report changes:
        /// taken from <paramref name="own"/>, the host's current state of the same item.</summary>
        public void TakeWorldOwned(ItemDetails own)
        {
            if (own == null) return;
            Vittles = own.Vittles;
            OvenDoor = own.OvenDoor;
            if (HasFood && own.HasFood) { Dried = own.Dried; Spoiled = own.Spoiled; }
            if (HasCookable && own.HasCookable) CookHeat = own.CookHeat;
            if (HasStove && own.HasStove) StoveHeat = own.StoveHeat;
            if (HasMug && own.HasMug) MugHeat = own.MugHeat;
            // A soup's spoiling is the host's too, but emptying the pot lowers it, by the game's
            // own rule (ShipItemSoup.DrinkOrSpill): the share of the energy that left.
            if (RecipeKind == 1 && own.RecipeKind == 1)
                SoupSpoiled = ScaleSoupSpoiled(own.SoupSpoiled, own.Energy + own.UncookedEnergy, Energy + UncookedEnergy);
        }
        public bool Equals(ItemDetails other) => Equals(other, true);
        /// <summary><paramref name="ageing"/> false leaves out the values the world moves by itself
        /// every frame (drying, spoiling, cooling); the sender decides about those separately.</summary>
        public bool Equals(ItemDetails other, bool ageing) => other != null &&
            HasFood.Equals(other.HasFood) &&
            (!ageing || Dried.Equals(other.Dried)) &&
            Smoked.Equals(other.Smoked) &&
            Salted.Equals(other.Salted) &&
            (!ageing || Spoiled.Equals(other.Spoiled)) &&
            InWater.Equals(other.InWater) &&
            HasCookable.Equals(other.HasCookable) &&
            (!ageing || CookHeat.Equals(other.CookHeat)) &&
            CookStoveId.Equals(other.CookStoveId) &&
            CookSlot.Equals(other.CookSlot) &&
            RecipeKind.Equals(other.RecipeKind) &&
            Water.Equals(other.Water) &&
            Energy.Equals(other.Energy) &&
            UncookedEnergy.Equals(other.UncookedEnergy) &&
            Vitamins.Equals(other.Vitamins) &&
            Protein.Equals(other.Protein) &&
            (!ageing || SoupSpoiled.Equals(other.SoupSpoiled)) &&
            SoupSalted.Equals(other.SoupSalted) &&
            TeaAmount.Equals(other.TeaAmount) &&
            CookedTeaAmount.Equals(other.CookedTeaAmount) &&
            TeaType.Equals(other.TeaType) &&
            HasStove.Equals(other.HasStove) &&
            (!ageing || StoveHeat.Equals(other.StoveHeat)) &&
            HasFuel.Equals(other.HasFuel) &&
            FuelLit.Equals(other.FuelLit) &&
            FuelInserted.Equals(other.FuelInserted) &&
            FuelStoveId.Equals(other.FuelStoveId) &&
            HasPipe.Equals(other.HasPipe) &&
            PipeHeat.Equals(other.PipeHeat) && HasClock == other.HasClock && ClockOpen == other.ClockOpen &&
            HasQuadrant == other.HasQuadrant && QuadrantInspect == other.QuadrantInspect && HasScroll == other.HasScroll &&
            ScrollOpen == other.ScrollOpen && ScrollPage == other.ScrollPage && HasTotem == other.HasTotem && TotemSpent == other.TotemSpent &&
            HasSpyglass == other.HasSpyglass && SpyglassLowered == other.SpyglassLowered && SpyglassZoom.Equals(other.SpyglassZoom) &&
            HasMug == other.HasMug && (!ageing || MugHeat.Equals(other.MugHeat)) &&
            Hammock == other.Hammock && OvenDoor == other.OvenDoor && SameVittles(Vittles, other.Vittles);

        private static bool SameVittles(byte[] first, byte[] second)
        {
            if (ReferenceEquals(first, second)) return true;
            if (first == null || second == null || first.Length != second.Length) return false;
            for (int i = 0; i < first.Length; i++)
                if (first[i] != second[i]) return false;
            return true;
        }
    }
}
