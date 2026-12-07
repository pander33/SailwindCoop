using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace SailwindCoop.Avatar
{
    /// <summary>24-bit sRGB color with explicit "unset" state for pure-C# avatar customization.</summary>
    public readonly struct Rgb24 : IEquatable<Rgb24>
    {
        public readonly byte R;
        public readonly byte G;
        public readonly byte B;
        public readonly bool IsSet;

        public Rgb24(byte r, byte g, byte b)
        {
            R = r;
            G = g;
            B = b;
            IsSet = true;
        }

        public float Rf => R / 255f;
        public float Gf => G / 255f;
        public float Bf => B / 255f;

        public static Rgb24 FromFloats(float r, float g, float b)
        {
            return new Rgb24(ClampByte(r * 255f), ClampByte(g * 255f), ClampByte(b * 255f));
        }

        public string ToHex()
        {
            return R.ToString("X2", CultureInfo.InvariantCulture)
                 + G.ToString("X2", CultureInfo.InvariantCulture)
                 + B.ToString("X2", CultureInfo.InvariantCulture);
        }

        public static bool TryParseHex(string s, out Rgb24 color)
        {
            color = default;
            if (string.IsNullOrWhiteSpace(s)) return false;
            string clean = s.Trim();
            if (clean.StartsWith("#", StringComparison.Ordinal)) clean = clean.Substring(1);
            if (clean.Length != 6) return false;
            if (!int.TryParse(clean, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int v)) return false;
            color = new Rgb24((byte)((v >> 16) & 0xFF), (byte)((v >> 8) & 0xFF), (byte)(v & 0xFF));
            return true;
        }

        public static Rgb24 Lerp(Rgb24 a, Rgb24 b, float t)
        {
            if (t <= 0f) return a;
            if (t >= 1f) return b;
            return new Rgb24(
                ClampByte(a.R + (b.R - a.R) * t),
                ClampByte(a.G + (b.G - a.G) * t),
                ClampByte(a.B + (b.B - a.B) * t));
        }

        public Rgb24 ScaleClamp(float factor)
        {
            return new Rgb24(
                ClampByte(R * factor),
                ClampByte(G * factor),
                ClampByte(B * factor));
        }

        public float DistanceSq(Rgb24 other)
        {
            float dr = Rf - other.Rf;
            float dg = Gf - other.Gf;
            float db = Bf - other.Bf;
            return dr * dr + dg * dg + db * db;
        }

        public bool Equals(Rgb24 other) => IsSet == other.IsSet && R == other.R && G == other.G && B == other.B;
        public override bool Equals(object obj) => obj is Rgb24 other && Equals(other);

        public override int GetHashCode()
        {
            if (!IsSet) return 0;
            unchecked { return (R << 16) | (G << 8) | B | 0x01000000; }
        }

        private static byte ClampByte(float value)
        {
            if (value <= 0f) return 0;
            if (value >= 255f) return 255;
            return (byte)Math.Round(value);
        }
    }

    public readonly struct NpcColorOption
    {
        public readonly string Name;
        public readonly Rgb24 Color;

        public NpcColorOption(string name, float r, float g, float b)
        {
            Name = name;
            Color = Rgb24.FromFloats(r, g, b);
        }
    }

    public sealed class NpcPartSlot
    {
        public readonly int Index;
        public readonly string Key;
        public readonly string Label;
        public readonly string MaleGroup;
        public readonly string FemaleGroup;
        public readonly string AllGenderGroup;
        public readonly string MalePairGroup;
        public readonly string FemalePairGroup;
        public readonly string AllGenderPairGroup;
        public readonly bool AllowsNone;
        public readonly bool MatchesTorso;
        public readonly bool Paintable;

        public NpcPartSlot(
            int index,
            string key,
            string label,
            string maleGroup = null,
            string femaleGroup = null,
            string allGenderGroup = null,
            string malePairGroup = null,
            string femalePairGroup = null,
            string allGenderPairGroup = null,
            bool allowsNone = false,
            bool matchesTorso = false,
            bool paintable = false)
        {
            Index = index;
            Key = key;
            Label = label;
            MaleGroup = maleGroup;
            FemaleGroup = femaleGroup;
            AllGenderGroup = allGenderGroup;
            MalePairGroup = malePairGroup;
            FemalePairGroup = femalePairGroup;
            AllGenderPairGroup = allGenderPairGroup;
            AllowsNone = allowsNone;
            MatchesTorso = matchesTorso;
            Paintable = paintable;
        }

        public string GroupName(bool isFemale) => AllGenderGroup ?? (isFemale ? FemaleGroup : MaleGroup);
        public string PairGroupName(bool isFemale) => AllGenderPairGroup ?? (isFemale ? FemalePairGroup : MalePairGroup);
    }

    public sealed class NpcColorSlot
    {
        public readonly int Index;
        public readonly string Key;
        public readonly string Label;
        public readonly string[] Props;
        public readonly NpcColorOption[] Palette;
        public readonly bool PerPart;
        private readonly Action<Rgb24, Rgb24, Action<string, Rgb24>> _expand;

        public NpcColorSlot(
            int index,
            string key,
            string label,
            string[] props,
            NpcColorOption[] palette,
            bool perPart,
            Action<Rgb24, Rgb24, Action<string, Rgb24>> expand)
        {
            Index = index;
            Key = key;
            Label = label;
            Props = props;
            Palette = palette;
            PerPart = perPart;
            _expand = expand;
        }

        public void Expand(Rgb24 chosen, Rgb24 skin, Action<string, Rgb24> put) => _expand(chosen, skin, put);
    }

    /// <summary>
    /// Pure-C# modular NPC appearance descriptor, serializer, collision resolver, and part/color mapping.
    /// Compiled into both SailwindCoop and RuntimeSmoke without UnityEngine dependencies.
    /// </summary>
    public sealed class NpcAppearance
    {
        public const string KeyPrefix = "npc:";
        public const string AutoKey = "npc:auto";
        public const string AutoWirePrefix = "npc:auto|";
        public const string CustomPrefix = "npc:custom|";
        public const int MaxAvatarKeyChars = 2048;
        public const int CoreSlotCount = 9;

        private const string StubbleKey = "stubble";
        private const string RgbSuffix = "_rgb";

        public static readonly string[] MaleSleeveGroups =
        {
            "Male_04_Arm_Upper_Right",
            "Male_05_Arm_Upper_Left",
            "Male_06_Arm_Lower_Right",
            "Male_07_Arm_Lower_Left",
        };

        public static readonly string[] FemaleSleeveGroups =
        {
            "Female_04_Arm_Upper_Right",
            "Female_05_Arm_Upper_Left",
            "Female_06_Arm_Lower_Right",
            "Female_07_Arm_Lower_Left",
        };

        public static readonly string[] ForbiddenGroups =
        {
            "All_02_Head_Attachment",
            "All_03_Chest_Attachment",
            "Elf_Ear",
            "Male_Head_No_Elements",
            "Female_Head_No_Elements",
            "Female_02_FacialHair",
        };

        public static readonly string[] AllKnownGroups =
        {
            "Male_Head_All_Elements",
            "Male_Head_No_Elements",
            "Male_01_Eyebrows",
            "Male_02_FacialHair",
            "Male_03_Torso",
            "Male_04_Arm_Upper_Right",
            "Male_05_Arm_Upper_Left",
            "Male_06_Arm_Lower_Right",
            "Male_07_Arm_Lower_Left",
            "Male_08_Hand_Right",
            "Male_09_Hand_Left",
            "Male_10_Hips",
            "Male_11_Leg_Right",
            "Male_12_Leg_Left",
            "Female_Head_All_Elements",
            "Female_Head_No_Elements",
            "Female_01_Eyebrows",
            "Female_02_FacialHair",
            "Female_03_Torso",
            "Female_04_Arm_Upper_Right",
            "Female_05_Arm_Upper_Left",
            "Female_06_Arm_Lower_Right",
            "Female_07_Arm_Lower_Left",
            "Female_08_Hand_Right",
            "Female_09_Hand_Left",
            "Female_10_Hips",
            "Female_11_Leg_Right",
            "Female_12_Leg_Left",
            "All_01_Hair",
            "All_02_Head_Attachment",
            "HeadCoverings_Base_Hair",
            "HeadCoverings_No_FacialHair",
            "HeadCoverings_No_Hair",
            "All_03_Chest_Attachment",
            "All_04_Back_Attachment",
            "All_05_Shoulder_Attachment_Right",
            "All_06_Shoulder_Attachment_Left",
            "All_07_Elbow_Attachment_Right",
            "All_08_Elbow_Attachment_Left",
            "All_09_Hips_Attachment",
            "All_10_Knee_Attachement_Right",
            "All_11_Knee_Attachement_Left",
            "Elf_Ear",
        };

        public static readonly NpcPartSlot[] Slots =
        {
            new NpcPartSlot(0,  "gender",     "Gender",      allowsNone: false, paintable: false),
            new NpcPartSlot(1,  "head",       "Head",        maleGroup: "Male_Head_All_Elements", femaleGroup: "Female_Head_All_Elements", allowsNone: false, paintable: false),
            new NpcPartSlot(2,  "hair",       "Hair",        allGenderGroup: "All_01_Hair", allowsNone: true, paintable: false),
            new NpcPartSlot(3,  "eyebrow",    "Eyebrows",    maleGroup: "Male_01_Eyebrows", femaleGroup: "Female_01_Eyebrows", allowsNone: false, paintable: false),
            new NpcPartSlot(4,  "facialhair", "Facial hair", maleGroup: "Male_02_FacialHair", femaleGroup: null, allowsNone: true, paintable: false),
            new NpcPartSlot(5,  "headgear",   "Hat",         allGenderGroup: "HeadCoverings_Base_Hair", allowsNone: true, paintable: true),
            new NpcPartSlot(6,  "torso",      "Torso",       maleGroup: "Male_03_Torso", femaleGroup: "Female_03_Torso", allowsNone: false, paintable: true),
            new NpcPartSlot(7,  "hips",       "Hips",        maleGroup: "Male_10_Hips", femaleGroup: "Female_10_Hips", allowsNone: false, paintable: true),
            new NpcPartSlot(8,  "legs",       "Legs",        maleGroup: "Male_11_Leg_Right", femaleGroup: "Female_11_Leg_Right", malePairGroup: "Male_12_Leg_Left", femalePairGroup: "Female_12_Leg_Left", allowsNone: false, paintable: true),
            new NpcPartSlot(9,  "hood",       "Hood",        allGenderGroup: "HeadCoverings_No_Hair", allowsNone: true, paintable: true),
            new NpcPartSlot(10, "face",       "Face cover",  allGenderGroup: "HeadCoverings_No_FacialHair", allowsNone: true, paintable: true),
            new NpcPartSlot(11, "back",       "Back",        allGenderGroup: "All_04_Back_Attachment", allowsNone: true, paintable: true),
            new NpcPartSlot(12, "shoulders",  "Shoulders",   allGenderGroup: "All_05_Shoulder_Attachment_Right", allGenderPairGroup: "All_06_Shoulder_Attachment_Left", allowsNone: true, paintable: true),
            new NpcPartSlot(13, "elbows",     "Elbows",      allGenderGroup: "All_07_Elbow_Attachment_Right", allGenderPairGroup: "All_08_Elbow_Attachment_Left", allowsNone: true, paintable: true),
            new NpcPartSlot(14, "knees",      "Knees",       allGenderGroup: "All_10_Knee_Attachement_Right", allGenderPairGroup: "All_11_Knee_Attachement_Left", allowsNone: true, paintable: true),
            new NpcPartSlot(15, "belt",       "Belt",        allGenderGroup: "All_09_Hips_Attachment", allowsNone: true, paintable: true),
            new NpcPartSlot(16, "gloves",     "Gloves",      maleGroup: "Male_08_Hand_Right", femaleGroup: "Female_08_Hand_Right", malePairGroup: "Male_09_Hand_Left", femalePairGroup: "Female_09_Hand_Left", allowsNone: true, matchesTorso: true, paintable: true),
        };

        public static readonly NpcColorOption[] SkinPalette =
        {
            new NpcColorOption("Pale",       0.96f, 0.84f, 0.74f),
            new NpcColorOption("Fair",       1.00f, 0.80f, 0.68f),
            new NpcColorOption("Light",      0.90f, 0.72f, 0.58f),
            new NpcColorOption("Tan",        0.80f, 0.62f, 0.46f),
            new NpcColorOption("Olive",      0.72f, 0.55f, 0.40f),
            new NpcColorOption("Brown",      0.58f, 0.40f, 0.28f),
            new NpcColorOption("Dark brown", 0.42f, 0.28f, 0.18f),
            new NpcColorOption("Deep",       0.28f, 0.18f, 0.12f),
        };

        public static readonly NpcColorOption[] HairPalette =
        {
            new NpcColorOption("Black",       0.10f, 0.09f, 0.08f),
            new NpcColorOption("Dark brown",  0.22f, 0.15f, 0.10f),
            new NpcColorOption("Brown",       0.36f, 0.24f, 0.15f),
            new NpcColorOption("Chestnut",    0.45f, 0.28f, 0.16f),
            new NpcColorOption("Auburn",      0.52f, 0.24f, 0.14f),
            new NpcColorOption("Red",         0.62f, 0.22f, 0.12f),
            new NpcColorOption("Ginger",      0.75f, 0.40f, 0.18f),
            new NpcColorOption("Blond",       0.80f, 0.65f, 0.40f),
            new NpcColorOption("Light blond", 0.89f, 0.78f, 0.55f),
            new NpcColorOption("Platinum",    0.90f, 0.86f, 0.75f),
            new NpcColorOption("Grey",        0.58f, 0.58f, 0.58f),
            new NpcColorOption("White",       0.88f, 0.88f, 0.86f),
        };

        public static readonly NpcColorOption[] ClothPalette =
        {
            new NpcColorOption("Linen",    0.92f, 0.90f, 0.85f),
            new NpcColorOption("Cream",    0.90f, 0.84f, 0.68f),
            new NpcColorOption("Sand",     0.80f, 0.70f, 0.52f),
            new NpcColorOption("Tan",      0.66f, 0.52f, 0.36f),
            new NpcColorOption("Umber",    0.45f, 0.32f, 0.22f),
            new NpcColorOption("Coffee",   0.28f, 0.20f, 0.14f),
            new NpcColorOption("Brick",    0.70f, 0.18f, 0.16f),
            new NpcColorOption("Maroon",   0.45f, 0.12f, 0.14f),
            new NpcColorOption("Pumpkin",  0.85f, 0.45f, 0.15f),
            new NpcColorOption("Mustard",  0.80f, 0.65f, 0.20f),
            new NpcColorOption("Forest",   0.25f, 0.50f, 0.25f),
            new NpcColorOption("Olive",    0.40f, 0.42f, 0.22f),
            new NpcColorOption("Teal",     0.18f, 0.48f, 0.48f),
            new NpcColorOption("Sky",      0.49f, 0.70f, 0.83f),
            new NpcColorOption("Denim",    0.25f, 0.42f, 0.70f),
            new NpcColorOption("Navy",     0.14f, 0.20f, 0.36f),
            new NpcColorOption("Plum",     0.42f, 0.25f, 0.50f),
            new NpcColorOption("Ash",      0.55f, 0.55f, 0.55f),
            new NpcColorOption("Charcoal", 0.25f, 0.25f, 0.27f),
            new NpcColorOption("Black",    0.10f, 0.10f, 0.11f),
        };

        public static readonly NpcColorOption[] LeatherPalette =
        {
            new NpcColorOption("Tan",       0.62f, 0.45f, 0.30f),
            new NpcColorOption("Saddle",    0.42f, 0.29f, 0.20f),
            new NpcColorOption("Chocolate", 0.28f, 0.19f, 0.13f),
            new NpcColorOption("Oxblood",   0.48f, 0.22f, 0.16f),
            new NpcColorOption("Black",     0.12f, 0.11f, 0.10f),
            new NpcColorOption("Smoke",     0.40f, 0.38f, 0.36f),
            new NpcColorOption("Olive",     0.36f, 0.36f, 0.24f),
        };

        public static readonly NpcColorOption[] MetalPalette =
        {
            new NpcColorOption("Steel",      0.63f, 0.62f, 0.56f),
            new NpcColorOption("Iron",       0.45f, 0.46f, 0.48f),
            new NpcColorOption("Bronze",     0.60f, 0.42f, 0.25f),
            new NpcColorOption("Brass",      0.72f, 0.58f, 0.28f),
            new NpcColorOption("Gold",       0.85f, 0.68f, 0.25f),
            new NpcColorOption("Silver",     0.78f, 0.80f, 0.82f),
            new NpcColorOption("Black iron", 0.20f, 0.20f, 0.22f),
        };

        // Skin MUST run before hair so stubble blends toward the skin color already written.
        public static readonly NpcColorSlot[] ColorSlots =
        {
            new NpcColorSlot(0, "c_skin", "Skin", new[] { "_Color_Skin", "_Color_Scar" }, SkinPalette, perPart: false,
                (c, skin, put) => {
                    put("_Color_Skin", c);
                    put("_Color_Scar", Rgb24.FromFloats(c.Rf * 0.95f, c.Gf * 0.72f, c.Bf * 0.66f));
                }),
            new NpcColorSlot(1, "c_hair", "Hair", new[] { "_Color_Hair", "_Color_Stubble" }, HairPalette, perPart: false,
                (c, skin, put) => {
                    put("_Color_Hair", c);
                    put("_Color_Stubble", Rgb24.Lerp(c, skin, 0.5f));
                }),
            new NpcColorSlot(2, "c_primary",   "Cloth",   new[] { "_Color_Primary" },   ClothPalette,   perPart: true,
                (c, skin, put) => put("_Color_Primary", c)),
            new NpcColorSlot(3, "c_secondary", "Trim",    new[] { "_Color_Secondary" }, ClothPalette,   perPart: true,
                (c, skin, put) => put("_Color_Secondary", c)),
            new NpcColorSlot(4, "c_leather",   "Leather", new[] { "_Color_Leather_Primary", "_Color_Leather_Secondary" }, LeatherPalette, perPart: true,
                (c, skin, put) => {
                    put("_Color_Leather_Primary", c);
                    put("_Color_Leather_Secondary", c.ScaleClamp(1.2f));
                }),
            new NpcColorSlot(5, "c_metal",     "Metal",   new[] { "_Color_Metal_Primary", "_Color_Metal_Secondary", "_Color_Metal_Dark" }, MetalPalette, perPart: true,
                (c, skin, put) => {
                    put("_Color_Metal_Primary", c);
                    put("_Color_Metal_Secondary", c.ScaleClamp(0.8f));
                    put("_Color_Metal_Dark", c.ScaleClamp(0.45f));
                }),
        };

        public static readonly string[] StubbleNames = { "Full", "Light", "None" };

        // Contrasting cloth pairs used to disambiguate identical legacy NPC keys by NetId.
        private static readonly int[] CollisionPrimaryIndices = { 16, 7, 11, 13, 9, 17, 10, 15, 5, 19 };
        private static readonly int[] CollisionSecondaryIndices = { 2, 1, 10, 19, 14, 1, 4, 2, 12, 7 };

        private static readonly Dictionary<string, int> SlotByKey = BuildSlotByKey();
        private static readonly Dictionary<string, int> ColorSlotByKey = BuildColorSlotByKey();

        public readonly byte[] Values = new byte[Slots.Length];
        public readonly byte[] Colors = new byte[ColorSlots.Length];
        public byte Stubble;
        public readonly Rgb24[] BodyRgb = new Rgb24[ColorSlots.Length];
        public readonly Rgb24[] PartRgb = new Rgb24[Slots.Length * ColorSlots.Length];

        public NpcAppearance()
        {
            Values[0] = 1; // Male default
            Values[1] = 1; // Head #1
            Values[3] = 1; // Eyebrows #1
            Values[6] = 1; // Torso #1
            Values[7] = 1; // Hips #1
            Values[8] = 1; // Legs #1
        }

        public static NpcAppearance Default() => new NpcAppearance();

        public NpcAppearance Clone()
        {
            var copy = new NpcAppearance { Stubble = Stubble };
            Array.Copy(Values, copy.Values, Values.Length);
            Array.Copy(Colors, copy.Colors, Colors.Length);
            Array.Copy(BodyRgb, copy.BodyRgb, BodyRgb.Length);
            Array.Copy(PartRgb, copy.PartRgb, PartRgb.Length);
            return copy;
        }

        public byte this[int slotIndex]
        {
            get => (slotIndex >= 0 && slotIndex < Values.Length) ? Values[slotIndex] : (byte)0;
            set
            {
                if (slotIndex < 0 || slotIndex >= Values.Length) return;
                Values[slotIndex] = value;
            }
        }

        public bool IsFemale => Values[0] == 2;

        public byte GetColor(int colorSlot)
            => (colorSlot >= 0 && colorSlot < Colors.Length) ? Colors[colorSlot] : (byte)0;

        public void SetColor(int colorSlot, byte paletteIndex)
        {
            if (colorSlot < 0 || colorSlot >= Colors.Length) return;
            Colors[colorSlot] = paletteIndex;
        }

        public bool TryGetRgb(int colorSlot, out Rgb24 color)
        {
            if (colorSlot >= 0 && colorSlot < BodyRgb.Length && BodyRgb[colorSlot].IsSet)
            {
                color = BodyRgb[colorSlot];
                return true;
            }
            color = default;
            return false;
        }

        public void SetRgb(int colorSlot, Rgb24? color)
        {
            if (colorSlot < 0 || colorSlot >= ColorSlots.Length) return;
            BodyRgb[colorSlot] = color ?? default;
            if (color.HasValue && color.Value.IsSet)
                Colors[colorSlot] = (byte)NearestPaletteIndex(colorSlot, color.Value);
        }

        public void SetRgbRaw(int colorSlot, Rgb24? color)
        {
            if (colorSlot < 0 || colorSlot >= ColorSlots.Length) return;
            BodyRgb[colorSlot] = color ?? default;
        }

        public bool TryGetPartRgb(int slotIndex, int colorSlot, out Rgb24 color)
        {
            int k = PartIndex(slotIndex, colorSlot);
            if (k >= 0 && PartRgb[k].IsSet)
            {
                color = PartRgb[k];
                return true;
            }
            color = default;
            return false;
        }

        public void SetPartRgb(int slotIndex, int colorSlot, Rgb24? color)
        {
            if (slotIndex < 0 || slotIndex >= Slots.Length || colorSlot < 0 || colorSlot >= ColorSlots.Length) return;
            if (!Slots[slotIndex].Paintable || !ColorSlots[colorSlot].PerPart) return;
            int k = PartIndex(slotIndex, colorSlot);
            if (k >= 0) PartRgb[k] = color ?? default;
        }

        public bool HasPartColors(int slotIndex)
        {
            if (slotIndex < 0 || slotIndex >= Slots.Length || !Slots[slotIndex].Paintable) return false;
            for (int c = 0; c < ColorSlots.Length; c++)
                if (PartRgb[slotIndex * ColorSlots.Length + c].IsSet) return true;
            return false;
        }

        public void ClearPartColors(int slotIndex)
        {
            if (slotIndex < 0 || slotIndex >= Slots.Length) return;
            for (int c = 0; c < ColorSlots.Length; c++)
                PartRgb[slotIndex * ColorSlots.Length + c] = default;
        }

        public void ClearAllColors()
        {
            Array.Clear(Colors, 0, Colors.Length);
            Array.Clear(BodyRgb, 0, BodyRgb.Length);
            Array.Clear(PartRgb, 0, PartRgb.Length);
            Stubble = 0;
        }

        public static int PartIndex(int slotIndex, int colorSlot)
        {
            if (slotIndex < 0 || slotIndex >= Slots.Length || colorSlot < 0 || colorSlot >= ColorSlots.Length) return -1;
            return slotIndex * ColorSlots.Length + colorSlot;
        }

        public static int IndexOfSlot(string key)
            => !string.IsNullOrEmpty(key) && SlotByKey.TryGetValue(key, out int i) ? i : -1;

        public static int IndexOfColorSlot(string key)
            => !string.IsNullOrEmpty(key) && ColorSlotByKey.TryGetValue(key, out int i) ? i : -1;

        public static int NearestPaletteIndex(int colorSlot, Rgb24 c)
        {
            if (colorSlot < 0 || colorSlot >= ColorSlots.Length) return 0;
            NpcColorOption[] p = ColorSlots[colorSlot].Palette;
            int best = 0;
            float bestD = float.MaxValue;
            for (int i = 0; i < p.Length; i++)
            {
                float d = c.DistanceSq(p[i].Color);
                if (d < bestD)
                {
                    bestD = d;
                    best = i + 1;
                }
            }
            return best;
        }

        public static byte NormalizeValue(int slotIndex, int count, int value)
        {
            if (slotIndex < 0 || slotIndex >= Slots.Length || count <= 0) return 0;
            int lo = Slots[slotIndex].AllowsNone ? 0 : 1;
            int span = count + 1 - lo;
            if (span <= 0) return (byte)lo;
            int v = (value - lo) % span;
            if (v < 0) v += span;
            return (byte)(v + lo);
        }

        public static int GetFallbackWearableCount(int slotIndex, bool isFemale)
        {
            if (slotIndex < 0 || slotIndex >= Slots.Length) return 0;
            if (slotIndex == 0) return 2;
            return GetFallbackGroupCount(Slots[slotIndex].GroupName(isFemale));
        }

        public static int GetFallbackGroupCount(string groupName)
        {
            if (string.IsNullOrEmpty(groupName)) return 0;
            switch (groupName)
            {
                case "Male_Head_All_Elements":
                case "Female_Head_All_Elements":
                    return 22;
                case "All_01_Hair":
                    return 38;
                case "Male_01_Eyebrows":
                    return 10;
                case "Female_01_Eyebrows":
                    return 7;
                case "Male_02_FacialHair":
                    return 18;
                case "HeadCoverings_Base_Hair":
                    return 11;
                case "Male_03_Torso":
                case "Female_03_Torso":
                    return 29;
                case "Male_04_Arm_Upper_Right":
                case "Male_05_Arm_Upper_Left":
                case "Female_04_Arm_Upper_Right":
                case "Female_05_Arm_Upper_Left":
                    return 21;
                case "Male_06_Arm_Lower_Right":
                case "Male_07_Arm_Lower_Left":
                case "Female_06_Arm_Lower_Right":
                case "Female_07_Arm_Lower_Left":
                    return 19;
                case "Male_08_Hand_Right":
                case "Male_09_Hand_Left":
                    return 18;
                case "Female_08_Hand_Right":
                case "Female_09_Hand_Left":
                    return 20;
                case "Male_10_Hips":
                case "Female_10_Hips":
                    return 29;
                case "Male_11_Leg_Right":
                case "Male_12_Leg_Left":
                case "Female_11_Leg_Right":
                case "Female_12_Leg_Left":
                    return 20;
                case "HeadCoverings_No_Hair":
                    return 13;
                case "HeadCoverings_No_FacialHair":
                    return 4;
                case "All_04_Back_Attachment":
                    return 15;
                case "All_05_Shoulder_Attachment_Right":
                case "All_06_Shoulder_Attachment_Left":
                    return 21;
                case "All_07_Elbow_Attachment_Right":
                case "All_08_Elbow_Attachment_Left":
                    return 6;
                case "All_09_Hips_Attachment":
                    return 13;
                case "All_10_Knee_Attachement_Right":
                case "All_11_Knee_Attachement_Left":
                    return 11;
                default:
                    return 0;
            }
        }

        public bool IsEffectiveFemale(Func<string, int> groupWearableCount)
        {
            if (!IsFemale || groupWearableCount == null) return false;
            return groupWearableCount("Female_03_Torso") > 0 && groupWearableCount("Female_Head_All_Elements") > 0;
        }

        /// <summary>
        /// Resolves which Synty groups and 0-based wearable child indices should be active for a given rig.
        /// Enforces female rig fallback, hood suppression of hair/hat, face-cover suppression of facial hair,
        /// torso-driven arm sleeves, and gloves=0 torso matching without mutating stored user choices.
        /// </summary>
        public void ResolveActiveGroups(Func<string, int> groupWearableCount, Dictionary<string, int> outChosenZeroBasedIndex)
        {
            if (groupWearableCount == null || outChosenZeroBasedIndex == null) return;
            outChosenZeroBasedIndex.Clear();

            bool female = IsEffectiveFemale(groupWearableCount);
            int torsoZeroBased = 0;
            bool rightHandPicked = false;
            bool leftHandPicked = false;

            for (int i = 1; i < Slots.Length; i++)
            {
                NpcPartSlot slot = Slots[i];
                string mainGroup = slot.GroupName(female);
                if (string.IsNullOrEmpty(mainGroup)) continue;

                int mainCount = groupWearableCount(mainGroup);
                if (mainCount <= 0) continue;

                int normalized = NormalizeValue(i, mainCount, Values[i]);
                if (slot.MatchesTorso && normalized == 0) continue;
                if (slot.AllowsNone && normalized == 0) continue;

                int zeroBased = (normalized - 1) % mainCount;
                outChosenZeroBasedIndex[mainGroup] = zeroBased;
                if (slot.Key == "torso") torsoZeroBased = zeroBased;
                if (slot.MatchesTorso) rightHandPicked = true;

                string pairGroup = slot.PairGroupName(female);
                if (!string.IsNullOrEmpty(pairGroup))
                {
                    int pairCount = groupWearableCount(pairGroup);
                    if (pairCount > 0)
                    {
                        outChosenZeroBasedIndex[pairGroup] = (normalized - 1) % pairCount;
                        if (slot.MatchesTorso) leftHandPicked = true;
                    }
                }
            }

            // Hood hides hair & hat cleanly without erasing the player's underlying choices.
            if (outChosenZeroBasedIndex.ContainsKey("HeadCoverings_No_Hair"))
            {
                outChosenZeroBasedIndex.Remove("All_01_Hair");
                outChosenZeroBasedIndex.Remove("HeadCoverings_Base_Hair");
            }

            // Face cover hides facial hair on males cleanly without erasing the player's beard choice.
            if (outChosenZeroBasedIndex.ContainsKey("HeadCoverings_No_FacialHair"))
                outChosenZeroBasedIndex.Remove("Male_02_FacialHair");

            // Arms & sleeves follow torso style continuously.
            string[] sleeves = female ? FemaleSleeveGroups : MaleSleeveGroups;
            for (int i = 0; i < sleeves.Length; i++)
            {
                int c = groupWearableCount(sleeves[i]);
                if (c > 0) outChosenZeroBasedIndex[sleeves[i]] = Math.Abs(torsoZeroBased) % c;
            }

            // Unpicked hands follow torso match so the character never lacks hands.
            if (!rightHandPicked)
            {
                string rightHandGroup = female ? "Female_08_Hand_Right" : "Male_08_Hand_Right";
                int c = groupWearableCount(rightHandGroup);
                if (c > 0) outChosenZeroBasedIndex[rightHandGroup] = Math.Abs(torsoZeroBased) % c;
            }
            if (!leftHandPicked)
            {
                string leftHandGroup = female ? "Female_09_Hand_Left" : "Male_09_Hand_Left";
                int c = groupWearableCount(leftHandGroup);
                if (c > 0) outChosenZeroBasedIndex[leftHandGroup] = Math.Abs(torsoZeroBased) % c;
            }
        }

        /// <summary>Gets the effective color for a whole-body color slot, falling back to templateColor.</summary>
        public Rgb24 EffectiveBodyColor(int colorSlot, Func<string, Rgb24> templateColor)
        {
            if (colorSlot < 0 || colorSlot >= ColorSlots.Length) return default;
            if (TryGetRgb(colorSlot, out Rgb24 custom)) return custom;
            int idx = GetColor(colorSlot);
            NpcColorOption[] palette = ColorSlots[colorSlot].Palette;
            if (idx > 0 && idx <= palette.Length) return palette[idx - 1].Color;
            string prop = ColorSlots[colorSlot].Props[0];
            return templateColor != null ? templateColor(prop) : default;
        }

        /// <summary>Resolves all whole-body shader properties including scar, stubble, leather, and metal shades.</summary>
        public void ResolveBodyShaderColors(Func<string, Rgb24> templateColor, Action<string, Rgb24> put)
        {
            if (put == null) return;
            Rgb24 effectiveSkin = templateColor != null ? templateColor("_Color_Skin") : default;
            Rgb24 effectiveStubble = templateColor != null ? templateColor("_Color_Stubble") : default;

            for (int i = 0; i < ColorSlots.Length; i++)
            {
                NpcColorSlot slot = ColorSlots[i];
                if (TryGetRgb(i, out Rgb24 chosen) ||
                    (GetColor(i) > 0 && GetColor(i) <= slot.Palette.Length && (chosen = slot.Palette[GetColor(i) - 1].Color).IsSet))
                {
                    if (i == 0) effectiveSkin = chosen;
                    slot.Expand(chosen, effectiveSkin, (prop, col) => {
                        if (prop == "_Color_Stubble") effectiveStubble = col;
                        put(prop, col);
                    });
                }
                else
                {
                    for (int p = 0; p < slot.Props.Length; p++)
                    {
                        string propName = slot.Props[p];
                        Rgb24 def = templateColor != null ? templateColor(propName) : default;
                        if (!def.IsSet) continue;
                        if (propName == "_Color_Skin") effectiveSkin = def;
                        if (propName == "_Color_Stubble") effectiveStubble = def;
                        put(propName, def);
                    }
                }
            }

            if (Stubble > 0 && effectiveSkin.IsSet && effectiveStubble.IsSet)
            {
                Rgb24 finalStubble = Stubble >= 2 ? effectiveSkin : Rgb24.Lerp(effectiveStubble, effectiveSkin, 0.6f);
                put("_Color_Stubble", finalStubble);
            }
        }

        /// <summary>Resolves per-part color overrides onto a renderer property setter. Returns true if any override applied.</summary>
        public bool ResolvePartShaderColors(int slotIndex, Rgb24 bodySkin, Action<string, Rgb24> put)
        {
            if (put == null || slotIndex < 0 || slotIndex >= Slots.Length || !Slots[slotIndex].Paintable) return false;
            bool any = false;
            for (int c = 0; c < ColorSlots.Length; c++)
            {
                if (!ColorSlots[c].PerPart || !TryGetPartRgb(slotIndex, c, out Rgb24 col)) continue;
                any = true;
                ColorSlots[c].Expand(col, bodySkin, put);
            }
            return any;
        }

        public bool GlovesOwnHands => Values[16] != 0 || HasPartColors(16);

        // ---- Serialization / key helpers -------------------------------------------------------------

        public string Serialize()
        {
            var sb = new StringBuilder(192);
            for (int i = 0; i < Slots.Length; i++)
            {
                if (sb.Length > 0) sb.Append(';');
                sb.Append(Slots[i].Key).Append('=').Append(Values[i]);
            }
            for (int c = 0; c < ColorSlots.Length; c++)
                sb.Append(';').Append(ColorSlots[c].Key).Append('=').Append(Colors[c]);
            if (Stubble != 0) sb.Append(';').Append(StubbleKey).Append('=').Append(Stubble);

            for (int c = 0; c < ColorSlots.Length; c++)
            {
                if (TryGetRgb(c, out Rgb24 rgb))
                    sb.Append(';').Append(ColorSlots[c].Key).Append(RgbSuffix).Append('=').Append(rgb.ToHex());
            }

            for (int s = 0; s < Slots.Length; s++)
            {
                for (int c = 0; c < ColorSlots.Length; c++)
                {
                    if (TryGetPartRgb(s, c, out Rgb24 rgb))
                        sb.Append(';').Append(Slots[s].Key).Append('.').Append(ColorSlots[c].Key).Append('=').Append(rgb.ToHex());
                }
            }
            return sb.ToString();
        }

        public string ToCustomKey() => CustomPrefix + Serialize();

        public static NpcAppearance Deserialize(string data)
        {
            var a = Default();
            if (string.IsNullOrWhiteSpace(data)) return a;
            try
            {
                string[] pairs = data.Split(';');
                for (int p = 0; p < pairs.Length; p++)
                {
                    string pair = pairs[p];
                    if (string.IsNullOrEmpty(pair)) continue;
                    int eq = pair.IndexOf('=');
                    if (eq <= 0 || eq >= pair.Length - 1) continue;
                    string key = pair.Substring(0, eq).Trim();
                    string val = pair.Substring(eq + 1).Trim();

                    int dot = key.IndexOf('.');
                    if (dot > 0)
                    {
                        int part = IndexOfSlot(key.Substring(0, dot));
                        int color = IndexOfColorSlot(key.Substring(dot + 1));
                        if (part >= 0 && color >= 0 && Rgb24.TryParseHex(val, out Rgb24 partRgb))
                            a.SetPartRgb(part, color, partRgb);
                        continue;
                    }

                    if (key.EndsWith(RgbSuffix, StringComparison.Ordinal))
                    {
                        int color = IndexOfColorSlot(key.Substring(0, key.Length - RgbSuffix.Length));
                        if (color >= 0 && Rgb24.TryParseHex(val, out Rgb24 bodyRgb))
                            a.SetRgbRaw(color, bodyRgb);
                        continue;
                    }

                    if (!int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed)) continue;
                    if (key == StubbleKey)
                    {
                        a.Stubble = (byte)ClampInt(parsed, 0, StubbleNames.Length - 1);
                        continue;
                    }

                    int colorSlot = IndexOfColorSlot(key);
                    if (colorSlot >= 0)
                    {
                        a.SetColor(colorSlot, (byte)ClampInt(parsed, 0, 255));
                        continue;
                    }

                    int slot = IndexOfSlot(key);
                    if (slot >= 0)
                        a[slot] = (byte)ClampInt(parsed, 0, 255);
                }
            }
            catch
            {
                return Default();
            }
            return a;
        }

        public static bool IsNpcKey(string selection)
            => !string.IsNullOrEmpty(selection) && selection.StartsWith(KeyPrefix, StringComparison.OrdinalIgnoreCase);

        public static bool IsCustomKey(string selection)
            => !string.IsNullOrEmpty(selection) && selection.StartsWith(CustomPrefix, StringComparison.OrdinalIgnoreCase);

        public static bool IsAutoKey(string selection, out ulong seed, out bool hasExplicitSeed)
        {
            seed = 0UL;
            hasExplicitSeed = false;
            if (string.IsNullOrWhiteSpace(selection)) return false;
            string s = selection.Trim();
            if (string.Equals(s, AutoKey, StringComparison.OrdinalIgnoreCase)) return true;
            if (!s.StartsWith(AutoWirePrefix, StringComparison.OrdinalIgnoreCase)) return false;
            string hex = s.Substring(AutoWirePrefix.Length).Trim();
            if (ulong.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong parsed) && parsed != 0UL)
            {
                seed = parsed;
                hasExplicitSeed = true;
            }
            return true;
        }

        public static bool IsLegacyNpcKey(string selection)
        {
            if (!IsNpcKey(selection) || IsCustomKey(selection) || IsAutoKey(selection, out _, out _))
                return false;
            string body = selection.Substring(KeyPrefix.Length);
            int sep = body.IndexOf('|');
            if (sep < 0) return false;
            for (int i = sep + 1; i < body.Length; i++)
            {
                char ch = body[i];
                if (ch != ',' && !char.IsWhiteSpace(ch))
                    return true;
            }
            return false;
        }

        public static bool TryParseCustomKey(string selection, out NpcAppearance appearance)
        {
            appearance = null;
            if (!IsCustomKey(selection)) return false;
            string body = selection.Substring(CustomPrefix.Length);
            appearance = Deserialize(body);
            return true;
        }

        public static string SanitizeSelection(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            var sb = new StringBuilder(raw.Length);
            for (int i = 0; i < raw.Length; i++)
            {
                char ch = raw[i];
                if (!char.IsControl(ch)) sb.Append(ch);
            }
            string trimmed = sb.ToString().Trim();
            if (trimmed.Length == 0) return "";
            if (trimmed.Length > MaxAvatarKeyChars) return IsNpcKey(trimmed) ? AutoKey : "";
            return trimmed;
        }

        /// <summary>
        /// Sanitizes a local or wire avatar key and migrates any empty, malformed, or legacy
        /// non-NPC value (such as old <c>avatar.bundle</c> selections) to <see cref="AutoKey"/>.
        /// </summary>
        public static string NormalizeNpcSelection(string raw)
        {
            string clean = SanitizeSelection(raw);
            if (IsAutoKey(clean, out _, out _) || IsCustomKey(clean) || IsLegacyNpcKey(clean))
                return clean;
            return AutoKey;
        }

        public static ulong DefaultUnseededAutoSeed => ComputeIdentitySeed("", "Player");

        // ---- Identity seeding & peer collision resolution -------------------------------------------

        public static ulong ComputeIdentitySeed(string playerGuid, string playerName)
        {
            string input = (playerGuid ?? "").Trim() + "|" + (playerName ?? "").Trim();
            const ulong OffsetBasis = 14695981039346656037UL;
            const ulong Prime = 1099511628211UL;
            ulong hash = OffsetBasis;
            for (int i = 0; i < input.Length; i++)
            {
                char ch = input[i];
                hash ^= (byte)(ch & 0xFF);
                hash *= Prime;
                hash ^= (byte)(ch >> 8);
                hash *= Prime;
            }
            return hash == 0UL ? 0x9E3779B97F4A7C15UL : hash;
        }

        public static string FormatAutoWireKey(string playerGuid, string playerName)
            => AutoWirePrefix + ComputeIdentitySeed(playerGuid, playerName).ToString("x16", CultureInfo.InvariantCulture);

        public static ulong MixCollisionSeed(ulong baseSeed, uint netId)
        {
            ulong z = baseSeed ^ (0x9E3779B97F4A7C15UL * (netId + 1UL));
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            z ^= z >> 31;
            return z == 0UL ? 0xD6E8FEB86659FD93UL : z;
        }

        public static NpcAppearance FromSeed(ulong seed, bool randomizeGender = false)
        {
            var a = Default();
            if (seed == 0UL) seed = 0x9E3779B97F4A7C15UL;

            if (randomizeGender)
            {
                ulong hg = StepHash(seed, 0);
                a[0] = (byte)(1 + (int)(hg % 2UL));
            }

            for (int i = 1; i < CoreSlotCount && i < Slots.Length; i++)
            {
                ulong h = StepHash(seed, i);
                if (i == 2) // hair: ~15% bald
                    a[i] = (h % 20UL) < 3UL ? (byte)0 : (byte)(1 + (int)((h >> 5) % 250UL));
                else if (i == 4) // facialhair: ~40% clean-shaven
                    a[i] = (h % 10UL) < 4UL ? (byte)0 : (byte)(1 + (int)((h >> 4) % 250UL));
                else if (i == 5) // hat: ~40% bareheaded
                    a[i] = (h % 10UL) < 4UL ? (byte)0 : (byte)(1 + (int)((h >> 4) % 250UL));
                else
                    a[i] = (byte)(1 + (int)(h % 250UL));
            }

            // Skin, hair, cloth, trim, and leather palettes.
            for (int c = 0; c < 5 && c < ColorSlots.Length; c++)
            {
                ulong hc = StepHash(seed ^ 0xA5A5A5A5A5A5A5A5UL, c + 17);
                a.SetColor(c, (byte)(1 + (int)(hc % (ulong)ColorSlots[c].Palette.Length)));
            }
            a.Stubble = (byte)(StepHash(seed, 41) % (ulong)StubbleNames.Length);
            return a;
        }

        public static NpcAppearance CreateRandom(Random rng, bool keepGender, byte currentGender)
        {
            if (rng == null) rng = new Random();
            var a = Default();
            a[0] = keepGender ? (byte)(currentGender == 2 ? 2 : 1) : (byte)(1 + rng.Next(2));
            for (int i = 1; i < CoreSlotCount && i < Slots.Length; i++)
            {
                if (i == 2 && rng.NextDouble() < 0.15) { a[i] = 0; continue; }
                if (i == 4 && rng.NextDouble() < 0.40) { a[i] = 0; continue; }
                if (i == 5 && rng.NextDouble() < 0.35) { a[i] = 0; continue; }
                a[i] = (byte)(1 + rng.Next(250));
            }
            // Optional belt/back/gloves occasionally; avoid heavy shoulder/elbow/knee armor clutter.
            if (rng.NextDouble() < 0.45) a[15] = (byte)(1 + rng.Next(250));
            if (rng.NextDouble() < 0.25) a[11] = (byte)(1 + rng.Next(250));
            if (rng.NextDouble() < 0.25) a[16] = (byte)(1 + rng.Next(250));

            for (int c = 0; c < ColorSlots.Length; c++)
                a.SetColor(c, (byte)(1 + rng.Next(ColorSlots[c].Palette.Length)));
            a.Stubble = (byte)rng.Next(StubbleNames.Length);
            return a;
        }

        public static void GetCollisionClothPair(uint tintId, out Rgb24 primary, out Rgb24 secondary)
        {
            uint step = tintId == 0 ? 1u : tintId - 1u;
            int idx = (int)(step % (uint)CollisionPrimaryIndices.Length);
            primary = ClothPalette[CollisionPrimaryIndices[idx] - 1].Color;
            secondary = ClothPalette[CollisionSecondaryIndices[idx] - 1].Color;
        }

        /// <summary>
        /// Resolves how a target player's avatar key renders given all active session peers:
        /// - Auto seeds colliding with a lower-NetId auto peer get mixed deterministically by targetNetId.
        /// - Legacy NPC keys colliding with a lower-NetId identical legacy key receive a NetId-based cloth tint.
        /// - Explicit custom outfits are preserved untouched so crews can wear matching uniforms intentionally.
        /// </summary>
        public static void ResolvePeerAppearance(
            uint targetNetId,
            string targetKey,
            IEnumerable<KeyValuePair<uint, string>> sessionPeers,
            out NpcAppearance resolvedAppearance,
            out bool isLegacyParts,
            out uint legacyCollisionTintId,
            out string signature)
        {
            string key = NormalizeNpcSelection(targetKey);

            if (IsAutoKey(key, out ulong seed, out bool hasExplicitSeed))
            {
                if (!hasExplicitSeed) seed = DefaultUnseededAutoSeed;
                bool collides = false;
                if (sessionPeers != null && targetNetId != 0)
                {
                    foreach (var kv in sessionPeers)
                    {
                        if (kv.Key == 0 || kv.Key >= targetNetId) continue;
                        string otherKey = NormalizeNpcSelection(kv.Value);
                        if (IsAutoKey(otherKey, out ulong otherSeed, out bool otherExplicit))
                        {
                            if (!otherExplicit) otherSeed = DefaultUnseededAutoSeed;
                            if (otherSeed == seed) { collides = true; break; }
                        }
                    }
                }
                ulong effectiveSeed = collides ? MixCollisionSeed(seed, targetNetId) : seed;
                resolvedAppearance = FromSeed(effectiveSeed);
                isLegacyParts = false;
                legacyCollisionTintId = 0;
                signature = "auto:" + effectiveSeed.ToString("x16", CultureInfo.InvariantCulture);
                return;
            }

            if (TryParseCustomKey(key, out NpcAppearance custom))
            {
                resolvedAppearance = custom;
                isLegacyParts = false;
                legacyCollisionTintId = 0;
                signature = "custom:" + custom.Serialize();
                return;
            }

            resolvedAppearance = null;
            isLegacyParts = true;
            legacyCollisionTintId = 0;
            if (sessionPeers != null && targetNetId != 0)
            {
                foreach (var kv in sessionPeers)
                {
                    if (kv.Key == 0 || kv.Key >= targetNetId) continue;
                    string other = NormalizeNpcSelection(kv.Value);
                    if (IsLegacyNpcKey(other) && string.Equals(other, key, StringComparison.OrdinalIgnoreCase))
                    {
                        legacyCollisionTintId = targetNetId;
                        break;
                    }
                }
            }
            signature = "legacy:" + key + "#" + legacyCollisionTintId.ToString(CultureInfo.InvariantCulture);
        }

        private static ulong StepHash(ulong seed, int index)
        {
            ulong h = seed * (0x9E3779B97F4A7C15UL + ((ulong)(index + 1) * 2654435761UL));
            h ^= h >> 29;
            h *= 0xBF58476D1CE4E5B9UL;
            h ^= h >> 31;
            return h;
        }

        private static int ClampInt(int v, int min, int max) => v < min ? min : (v > max ? max : v);

        private static Dictionary<string, int> BuildSlotByKey()
        {
            var d = new Dictionary<string, int>(Slots.Length, StringComparer.Ordinal);
            for (int i = 0; i < Slots.Length; i++) d[Slots[i].Key] = i;
            return d;
        }

        private static Dictionary<string, int> BuildColorSlotByKey()
        {
            var d = new Dictionary<string, int>(ColorSlots.Length, StringComparer.Ordinal);
            for (int i = 0; i < ColorSlots.Length; i++) d[ColorSlots[i].Key] = i;
            return d;
        }
    }
}
