using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    public sealed class ParsedSaveObject
    {
        public int SceneIndex;
        public Vector3 Position;
        public Quaternion Rotation = Quaternion.identity;
        public Quaternion SinkRotation = Quaternion.identity;
        public bool ExtraSetting;
        public float ExtraValue;
        public float ExtraValue1;
        public float ExtraValue2;
        public bool HasCustomization;
        internal bool HasTypedHullCustomization, HasTexture;
        // Detached reverse-export validation only. These observations are not world state and
        // do not select a hull, change import defaults, or qualify a native scene.
        internal int SerializedMastSlots = -1;
        internal bool HasSerializedPartOptions, HasSerializedHullColors;
        internal int SerializedSailCount = -1;
        internal int SerializedPartCount = -1;
        internal bool HasExactNativeSails;
        public int[] PartLayout = Array.Empty<int>();
        public int[] HullColors = Array.Empty<int>();
        public bool HasSailsList;
        public NetSailConfiguration[] Sails = Array.Empty<NetSailConfiguration>();
        public string ModRig = "";
    }

    public sealed class ParsedSavePrefab
    {
        public int PrefabIndex;
        public Vector3 Position;
        public Quaternion Rotation = Quaternion.identity;
        public int InventorySlot = -1;
        public int CrateId;
        public bool IsSold;
        public bool IsNailed;
        public float ItemHealth;
        public float ItemAmount;
        public float[] ExtraValues = new float[5];
        public int ItemMissionIndex = -1;
        public int ItemParentObject;
        public int DaysInStorage;
        public int InstanceId;
    }

    public sealed class ParsedVanillaSave
    {
        public int GameDay = 1;
        public float TimeOfDay = 10.0f;
        public int GameVersion = 1;
        public int LastVisitedPort = -1;
        public int CurrentCurrency;
        public int[] PlayerCurrency = new int[4];
        public int[] PlayerReputation = new int[8];
        public float[] CurrencyRates;
        public float[] ItemSpawnerCooldowns;
        // Exact native root with an absent/null or successfully resolved Single[] field.
        // An unknown root or an unresolved/wrong-typed field is not an empty baseline.
        internal bool HasReadableForageBaseline;
        public float Food = 100f;
        public float Water = 100f;
        public float Sleep = 100f;
        public float Vitamins = 100f;
        public float Protein = 100f;
        public float Alcohol;
        public float FoodDebt = 100f, SleepDebt = 100f;
        public float TobaccoWhite, TobaccoGreen, TobaccoBlack, TobaccoBrown;
        public bool HasPlayerPose;
        public Vector3 PlayerPosition;
        public Quaternion PlayerRotation = Quaternion.identity;
        public readonly List<ParsedSaveObject> Objects = new List<ParsedSaveObject>();
        public readonly List<ParsedSavePrefab> Prefabs = new List<ParsedSavePrefab>();
        public readonly List<MissionEntry> SavedMissions = new List<MissionEntry>(5);
        public readonly Dictionary<string, string> ModData = new Dictionary<string, string>(StringComparer.Ordinal);

        // Filled only by TryParseNativeCopy: the port tables exactly as written, null where absent.
        // A price row is its length, or -1. Import never reads them.
        internal float[][] NativeSupply;
        internal int[] NativePriceRows;
        internal int NativeDemandRows = -1;

        // Names the active scene objects that the import could not identify; null when there are none.
        internal string FleetWarning;
    }

    /// <summary>
    /// Pure-.NET read-only MS-NRBF parser for Sailwind vanilla <c>slot*.save</c> files.
    /// Zero Unity / Assembly-CSharp / BinaryFormatter.Deserialize dependencies: safely imports
    /// raw single-player or P2P co-op save files dropped directly onto a headless Linux/Windows VPS.
    /// </summary>
    public static class VanillaSaveImporter
    {
        // A nonzero dock slot in 1.0.6 carries the linear length in extraValue1.
        // Slot 1 overlaps a fully lowered anchor. A fraction alone is never a rope.
        internal static bool HasSavedMooringLength(float slot, float length) =>
            slot >= 1f && slot < int.MaxValue && slot == Math.Floor(slot) && length > 0f && length <= 120f;

        // The game writes an empty extra-texture list for every row, ropes and anchors included.
        internal static bool HasTexture(byte[] texture, IEnumerable<object> extra) =>
            texture != null || (extra != null && extra.Any(t => t != null));

        // Active 1.0.6 level24 SaveableObject identities, not ranges of arbitrary item parents:
        // NPCBoatController groups and WanderingStorm. The registered Cutter at 252 is a
        // legacy identity, not proof that the stock wandering storm is a player vessel.
        private static bool IsStockScenery(int i) =>
            (i >= 100 && i <= 104) || (i >= 110 && i <= 113) || (i >= 120 && i <= 123) || (i >= 252 && i <= 254);

        internal readonly struct FleetScene
        {
            internal readonly int Id;
            internal readonly Vector3 Position;
            internal readonly float Value, Length;
            internal readonly bool Active, Rig, Texture;
            internal FleetScene(int id, Vector3 pos, bool active, bool rig, bool texture, float value, float length)
            { Id = id; Position = pos; Active = active; Rig = rig; Texture = texture; Value = value; Length = length; }
        }

        internal sealed class FleetLayout
        {
            internal readonly bool[] Owned, Houses;
            internal readonly List<Attachment> Links = new List<Attachment>();
            // Active objects that nothing identifies as a vessel or its gear. They stay in the source save.
            internal readonly List<int> Skipped = new List<int>();
            internal string Warning => Skipped.Count == 0 ? null :
                "Active save objects of an unknown kind are left out of the new world: " + string.Join(", ", Skipped) + ". The source save does not change.";
            internal FleetLayout(int count) { Owned = new bool[count]; Houses = new bool[count]; }

            internal void ApplyAttachments(WorldDatabase db, Dictionary<int, Guid> boatByScene)
            {
                foreach (Attachment link in Links)
                {
                    if (!boatByScene.TryGetValue(link.Parent, out Guid id) || !db.Vessels.TryGetValue(id, out VesselRecord hull))
                        continue; // known gear belonging to an unowned vessel
                    if (link.Anchor)
                    {
                        if (!hull.AnchorSet) { hull.AnchorSet = true; hull.AnchorLength = link.Row.Value; }
                    }
                    else
                    {
                        // A Unity mooring slot is not a Dedicated dock ID.
                        float distance = Vector3.Distance(hull.RealPos, link.Row.Position);
                        hull.Moorings.Add(new MooringLinkDto
                        {
                            MooringIndex = (byte)link.Offset, IsActive = true, TargetRealPos = link.Row.Position,
                            SpringLength = link.SavedLength ? link.Row.Length : Math.Max(1.5f, distance * 1.05f),
                        });
                    }
                }
            }
        }

        internal enum FleetSlotKind : byte { Other, Hull, Rope, Anchor }

        // What a saved scene ID is in the loaded game, mods included. A server has no such list.
        internal readonly struct FleetSlot
        {
            internal readonly FleetSlotKind Kind;
            internal readonly int Parent, Offset;
            private FleetSlot(FleetSlotKind kind, int parent, int offset) { Kind = kind; Parent = parent; Offset = offset; }
            internal static readonly FleetSlot Other = new FleetSlot(FleetSlotKind.Other, 0, 0);
            internal static readonly FleetSlot Hull = new FleetSlot(FleetSlotKind.Hull, 0, 0);
            internal static FleetSlot Rope(int hull, int index) => new FleetSlot(FleetSlotKind.Rope, hull, index);
            internal static FleetSlot AnchorOf(int hull) => new FleetSlot(FleetSlotKind.Anchor, hull, 0);
        }

        internal readonly struct Attachment
        {
            internal readonly FleetScene Row;
            internal readonly int Parent, Offset;
            internal readonly bool Anchor, SavedLength;
            internal Attachment(FleetScene row, int parent, int offset, bool anchor, bool savedLength)
            { Row = row; Parent = parent; Offset = offset; Anchor = anchor; SavedLength = savedLength; }
        }

        // In stock level24 (Steam 27613042) each of these eight MooringSets
        // has exactly four SaveableObject ropes. MooringSet.Awake assigns parent+1+i.
        // Their Anchor components are authored at parent+9. A custom catalogue entry
        // describes the hull only: it does not reserve any neighboring scene IDs.
        private static bool StockAttachmentSlot(int id, out int parent, out int slot)
        {
            parent = (id / 10) * 10;
            slot = id - parent;
            switch (parent)
            {
                case 10: case 20: case 30: case 40: case 50: case 70: case 80: case 90:
                    return (slot >= 1 && slot <= 4) || slot == 9;
                default: return false;
            }
        }

        // Ropes of boats nobody bought stay in the save, often far from their hull or without
        // its row. A dock slot (or a length no hull damage value can have) proves the rope.
        private static bool IsUnownedStockRope(FleetScene row, Dictionary<int, FleetScene> hulls) =>
            StockAttachmentSlot(row.Id, out int parent, out int slot) && slot != 9 &&
            !(hulls.TryGetValue(parent, out FleetScene hull) && hull.Active) &&
            row.Value >= 1f && row.Value < int.MaxValue && row.Value == Math.Floor(row.Value) &&
            (row.Length == 0f || HasSavedMooringLength(row.Value, row.Length)) && (row.Value >= 2f || row.Length > 1f);

        // A saved native line must re-import into the SAME canonical rope of the SAME hull.
        internal static bool IsStockMooringScene(int hull, int rope, int scene) =>
            StockAttachmentSlot(scene, out int parent, out int slot) && parent == hull && slot != 9 && slot - 1 == rope;

        internal static bool IsStockAnchorScene(int hull, int scene) =>
            StockAttachmentSlot(scene, out int parent, out int slot) && parent == hull && slot == 9;

        private static bool TryAttach(FleetScene row, Dictionary<int, FleetScene> hulls, int parent, int offset, bool anchor,
            out Attachment link)
        {
            link = default;
            if (!hulls.TryGetValue(parent, out FleetScene hull)) return false;
            // The game lowers a distant island with its docks. No dock is below the waterline:
            // put such a rope back at the usual dock height so that the client finds the dock.
            if (!anchor && row.Position.y < hull.Position.y - 3f)
                row = new FleetScene(row.Id, new Vector3(row.Position.x, hull.Position.y + 2f, row.Position.z),
                    row.Active, row.Rig, row.Texture, row.Value, row.Length);
            if (!((row.Position - hull.Position).sqrMagnitude <= 120f * 120f)) return false;
            bool saved = false;
            if (anchor)
            {
                if (!(row.Value > 0.001f && row.Value <= 1.05f)) return false;
            }
            else
            {
                saved = HasSavedMooringLength(row.Value, row.Length);
                if (!saved && !IsDockSlotWithoutLength(row) && !(Math.Abs(row.Value) <= 0.001f)) return false;
            }
            link = new Attachment(row, parent, offset, anchor, saved);
            return true;
        }

        // Old native saves have a dock slot but no stored linear length.
        private static bool IsDockSlotWithoutLength(FleetScene row) =>
            row.Value >= 1f && row.Value < int.MaxValue && row.Value == Math.Floor(row.Value) && row.Length == 0f;

        // Ship mods follow the native layout: the hull, then its four ropes, then its anchor. Without the
        // loaded game, take only a row with the values of a moored rope or a set anchor.
        private static bool TryGuessModdedGear(FleetScene row, Dictionary<int, FleetScene> hulls, out Attachment link)
        {
            link = default;
            for (int slot = 1; slot <= 9; slot++)
            {
                int parent = row.Id - slot;
                if (!hulls.ContainsKey(parent)) continue;
                if (StockAttachmentSlot(parent + 1, out _, out _)) return false; // the native layout is known exactly
                bool measured = HasSavedMooringLength(row.Value, row.Length);
                // A fully lowered anchor is saved as 1 without a length, like an old line at dock slot 1.
                // Above the four ropes the layout has only the anchor.
                return slot <= 4 ? (measured || IsDockSlotWithoutLength(row)) && TryAttach(row, hulls, parent, slot - 1, false, out link)
                    : !measured && TryAttach(row, hulls, parent, 0, true, out link);
            }
            return false;
        }

        // Every converter resolves the fleet here. An object that nothing identifies is left out and
        // reported in Skipped: a mod's unknown object must never stop the import.
        // itemParentObject also names docks and houses, so cargo proves a hull only when neither
        // the loaded game nor the native layout says otherwise.
        internal static void ReadFleet<T, P>(IList<T> rows, Func<T, FleetScene> read, IList<P> prefabs, Func<P, int> deckParent,
            out FleetLayout layout, IReadOnlyDictionary<int, FleetSlot> live = null) where T : class where P : class
        {
            layout = new FleetLayout(rows?.Count ?? 0);
            if (layout.Owned.Length == 0) return;
            var parents = new HashSet<int>();
            if (prefabs != null)
                foreach (P item in prefabs)
                    if (item != null) parents.Add(deckParent(item));

            var hulls = new Dictionary<int, FleetScene>();
            var gear = new List<FleetScene>();
            for (int i = 0; i < rows.Count; i++)
            {
                if (rows[i] == null) continue;
                FleetScene row = read(rows[i]);
                if (row.Id <= 0 || row.Id >= ushort.MaxValue) continue;
                FleetSlot slot = default;
                bool known = live != null && live.TryGetValue(row.Id, out slot);
                bool hull = row.Rig || (known && slot.Kind == FleetSlotKind.Hull &&
                    (row.Id == 252 || !IsStockScenery(row.Id)));
                if (!hull && !IsStockScenery(row.Id) && !StockAttachmentSlot(row.Id, out _, out _) &&
                    VesselCatalogService.Default.TryGetVessel(row.Id, out VesselCatalogEntry entry))
                {
                    if (entry.IsHouse)
                    {
                        layout.Houses[i] = row.Active;
                        continue;
                    }
                    hull = true;
                }
                // The legacy Cutter shares 252 with the native wandering storm; a storm has no cargo or hull texture.
                if (!hull && !known && row.Active && (row.Texture || parents.Contains(row.Id)))
                    hull = row.Id == 252 || (!IsStockScenery(row.Id) && !StockAttachmentSlot(row.Id, out _, out _));
                if (hull)
                {
                    layout.Owned[i] = row.Active;
                    // The first owned native row supplies this ID's authoritative pose.
                    // An unowned hull still positively identifies its mooring gear.
                    if (!hulls.TryGetValue(row.Id, out FleetScene previous) || (!previous.Active && row.Active))
                        hulls[row.Id] = row;
                }
                else if (row.Active && !IsStockScenery(row.Id)) gear.Add(row);
            }

            foreach (FleetScene row in gear)
            {
                Attachment link;
                bool found;
                if (StockAttachmentSlot(row.Id, out int parent, out int slot))
                {
                    if (IsUnownedStockRope(row, hulls)) continue;
                    link = default;
                    found = !row.Texture && TryAttach(row, hulls, parent, slot == 9 ? 0 : slot - 1, slot == 9, out link);
                }
                else if (live != null && live.TryGetValue(row.Id, out FleetSlot exact))
                {
                    link = default;
                    found = (exact.Kind == FleetSlotKind.Rope || exact.Kind == FleetSlotKind.Anchor) &&
                        TryAttach(row, hulls, exact.Parent, exact.Offset, exact.Kind == FleetSlotKind.Anchor, out link);
                }
                else found = TryGuessModdedGear(row, hulls, out link);
                if (found) layout.Links.Add(link);
                else layout.Skipped.Add(row.Id);
            }
        }

        internal static void ReadFleet(ParsedVanillaSave parsed, out FleetLayout layout) =>
            ReadFleet(parsed.Objects, o => new FleetScene(o.SceneIndex, o.Position, o.ExtraSetting,
                o.HasTypedHullCustomization, o.HasTexture, o.ExtraValue, o.ExtraValue1), parsed.Prefabs,
                p => p.CrateId <= 0 && (p.InventorySlot < 0 || p.InventorySlot >= 100) ? p.ItemParentObject : 0, out layout);

        internal const int MaxSaveBytes = 64 * 1024 * 1024;
        private const int MaxRecords = 2000000;
        private const int MaxArrayLen = 8 * 1024 * 1024;

        private sealed class NrbfRef
        {
            public readonly int Id;
            public NrbfRef(int id) { Id = id; }
        }

        private sealed class NrbfClassDef
        {
            public string Name;
            public int LibraryId;
            public string[] FieldNames;
            public byte[] BinaryTypes;
            public object[] AdditionalInfos;
        }

        private sealed class NrbfInstance
        {
            public NrbfClassDef Definition;
            public string ClassName => Definition.Name;
            public readonly Dictionary<string, object> Fields = new Dictionary<string, object>(StringComparer.Ordinal);
        }

        public static bool LooksLikeNrbfSave(byte[] bytes)
        {
            if (bytes == null || bytes.Length < 24) return false;
            // MS-NRBF SerializedStreamHeader: recordType=0, rootId(4), headerId=-1(FF FF FF FF), major=1, minor=0
            return bytes[0] == 0 &&
                   bytes[5] == 0xFF && bytes[6] == 0xFF && bytes[7] == 0xFF && bytes[8] == 0xFF &&
                   bytes[9] == 1 && bytes[10] == 0 && bytes[11] == 0 && bytes[12] == 0;
        }

        public static bool LooksLikeNrbfSaveFile(string path)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return false;
                var info = new FileInfo(path);
                if (info.Length < 24 || info.Length > MaxSaveBytes) return false;
                byte[] head = new byte[24];
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    if (fs.Read(head, 0, head.Length) < 24) return false;
                }
                return LooksLikeNrbfSave(head);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Finds a vanilla <c>*.save</c> file dropped into <paramref name="worldDir"/> (or <paramref name="secondarySearchDir"/>,
        /// or passed explicitly) when the world directory does not yet have an initialized WorldServer checkpoint manifest.
        /// </summary>
        public static string FindDroppedSaveFile(string worldDir, string explicitSavePath = null, string secondarySearchDir = null)
        {
            if (!string.IsNullOrWhiteSpace(explicitSavePath))
            {
                string full = Path.GetFullPath(explicitSavePath.Trim());
                return LooksLikeNrbfSaveFile(full) ? full : null;
            }

            string fromWorldDir = FindNewestDroppedSaveInDirectory(worldDir, includeTemplateFallback: true);
            if (fromWorldDir != null)
                return fromWorldDir;

            return FindNewestDroppedSaveInDirectory(secondarySearchDir, includeTemplateFallback: false);
        }

        private static string FindNewestDroppedSaveInDirectory(string dir, bool includeTemplateFallback)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
                return null;

            string best = null;
            DateTime bestTimeUtc = DateTime.MinValue;
            try
            {
                string[] candidates = Directory.GetFiles(dir, "*.save", SearchOption.TopDirectoryOnly);
                for (int i = 0; i < candidates.Length; i++)
                {
                    string file = candidates[i];
                    string name = Path.GetFileName(file);
                    if (string.Equals(name, "template.save", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(name, CheckpointWriter.Pro6TemplateName, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (!LooksLikeNrbfSaveFile(file))
                        continue;
                    DateTime wt = File.GetLastWriteTimeUtc(file);
                    if (best == null || wt > bestTimeUtc)
                    {
                        best = file;
                        bestTimeUtc = wt;
                    }
                }
            }
            catch { }

            if (best != null || !includeTemplateFallback)
                return best;

            string templateCandidate = CheckpointWriter.TemplatePath(dir);
            return LooksLikeNrbfSaveFile(templateCandidate) ? templateCandidate : null;
        }

        public static bool TryImportToDatabase(
            byte[] rawSaveBytes,
            string worldId,
            out WorldDatabase db,
            out ParsedVanillaSave parsed,
            out string error)
        {
            db = null;
            if (!TryParse(rawSaveBytes, out parsed, out error))
                return false;
            error = WorldContentStarterBeltLedger.SoloImportError(parsed.ModData, parsed.Prefabs.Where(p => p != null).Select(p => p.PrefabIndex));
            if (error != null) return false;
            foreach (var row in parsed.Prefabs)
                if (row != null && !VanillaItemCatalog.Items.ContainsKey(row.PrefabIndex))
                {
                    error = "Unknown item prefab #" + row.PrefabIndex + ". Import this modded save through a host with its item mods installed.";
                    return false;
                }
            ReadFleet(parsed, out FleetLayout fleet);
            parsed.FleetWarning = fleet.Warning;
            for (int i = 0; i < parsed.Objects.Count; i++)
            {
                if (!fleet.Owned[i]) continue;
                var hull = parsed.Objects[i];
                error = WorldDatabase.VesselRigProblem(hull.SceneIndex, Math.Max(hull.PartLayout.Length, hull.SerializedPartCount), hull.HullColors.Length,
                    hull.SerializedSailCount, hull.ModRig);
                if (error == null && hull.HasSerializedPartOptions && hull.SerializedPartCount != hull.PartLayout.Length)
                    error = "Ship #" + hull.SceneIndex + " has an unreadable part layout; no world was imported.";
                if (error == null && hull.HasSailsList && hull.SerializedSailCount != hull.Sails.Length)
                    error = "Ship #" + hull.SceneIndex + " has an unreadable sail list; no world was imported.";
                if (error == null && !hull.HasCustomization && !string.IsNullOrEmpty(hull.ModRig))
                    error = "Ship #" + hull.SceneIndex + " has mod rig metadata without native customization; no world was imported.";
                if (error != null) return false;
            }

            db = WorldDatabase.CreateDefault(worldId);
            db.IsNewWorld = false;
            db.StartRegion = (parsed.CurrentCurrency >= 0 && parsed.CurrentCurrency <= 2) ? parsed.CurrentCurrency : 0;
            db.GameDay = Math.Max(1, parsed.GameDay);
            db.TimeOfDay = parsed.TimeOfDay;
            if (parsed.HasPlayerPose)
            {
                db.DefaultSpawnPos = parsed.PlayerPosition;
                db.DefaultSpawnRot = parsed.PlayerRotation;
            }
            VanillaExportState.CaptureCurrencyRates(db, parsed.CurrencyRates);
            try
            {
                VanillaExportState.CaptureModData(db, parsed.ModData);
            }
            catch (Exception ex) when (ex is InvalidDataException || ex is EncoderFallbackException)
            {
                error = "Imported mod data cannot be saved: " + ex.Message;
                db = null;
                return false;
            }

            db.Vessels.Clear();
            db.VesselByBoatIndex.Clear();
            db.Items.Clear();

            var boatByScene = new Dictionary<int, Guid>();
            var reservedBoatIndices = new HashSet<ushort>();

            for (int i = 0; i < parsed.Objects.Count; i++)
            {
                ParsedSaveObject obj = parsed.Objects[i];
                if (obj != null && obj.SceneIndex > 0 && obj.SceneIndex < ushort.MaxValue)
                    reservedBoatIndices.Add((ushort)obj.SceneIndex);
            }

            var assignedDirect = new HashSet<ushort>();
            for (int i = 0; i < parsed.Objects.Count; i++)
            {
                ParsedSaveObject obj = parsed.Objects[i];
                if (!fleet.Owned[i]) continue;

                ushort boatIdx;
                if (assignedDirect.Add((ushort)obj.SceneIndex))
                {
                    boatIdx = (ushort)obj.SceneIndex;
                }
                else
                {
                    boatIdx = db.AllocateBoatIndex(reservedBoatIndices);
                    if (boatIdx == 0)
                    {
                        error = "No free boat index for a duplicate vessel in this save.";
                        db = null;
                        return false;
                    }
                }

                if (boatIdx >= db.NextBoatIndex)
                    db.NextBoatIndex = (ushort)Math.Min(ushort.MaxValue - 1, boatIdx + 1);

                bool hasCustomRig = obj.HasCustomization &&
                    ((obj.Sails != null && obj.Sails.Length > 0) || !string.IsNullOrEmpty(obj.ModRig));
                var vessel = new VesselRecord
                {
                    VesselId = Guid.NewGuid(),
                    BoatIndex = boatIdx,
                    Generation = 1,
                    PrefabIndex = obj.SceneIndex,
                    RealPos = obj.Position,
                    Rot = obj.Rotation,
                    WaterLevel = obj.ExtraValue,
                    HullDamage = obj.ExtraValue1,
                    Oakum = obj.ExtraValue2,
                    PartLayout = obj.PartLayout != null ? (int[])obj.PartLayout.Clone() : Array.Empty<int>(),
                    HullColors = obj.HullColors != null ? (int[])obj.HullColors.Clone() : Array.Empty<int>(),
                    HasCustomRig = hasCustomRig,
                    Sails = hasCustomRig ? VesselRecord.CloneSails(obj.Sails) : Array.Empty<NetSailConfiguration>(),
                    ModRig = hasCustomRig ? (obj.ModRig ?? "") : "",
                    SimState = VesselSimState.Parked,
                };
                db.Vessels[vessel.VesselId] = vessel;
                db.VesselByBoatIndex[boatIdx] = vessel.VesselId;
                if (!boatByScene.ContainsKey(obj.SceneIndex))
                    boatByScene[obj.SceneIndex] = vessel.VesselId;
            }

            // Import owned vanilla houses (sceneIndex 201..206 with extraSetting == true).
            CrewRecord importedHouseCrew = null;
            for (int i = 0; i < parsed.Objects.Count; i++)
            {
                ParsedSaveObject obj = parsed.Objects[i];
                if (fleet.Houses[i])
                {
                    if (importedHouseCrew == null)
                        importedHouseCrew = db.GetOrCreateGlobalSingleCrew();
                    db.OwnedHouses[(ushort)obj.SceneIndex] = importedHouseCrew.CrewId;
                }
            }

            fleet.ApplyAttachments(db, boatByScene);

            // If no player pose was found in sceneIndex 0, spawn near the first owned boat.
            if (!parsed.HasPlayerPose)
            {
                foreach (var v in db.Vessels.Values)
                {
                    db.DefaultSpawnPos = v.RealPos + new Vector3(0f, 2f, 0f);
                    db.DefaultSpawnRot = v.Rot;
                    break;
                }
            }

            var pendingOwner = new PlayerRecord
            {
                Food = VanillaOwnerImport.FiniteOr(parsed.Food, 100f),
                FoodDebt = parsed.FoodDebt > 0f ? VanillaOwnerImport.FiniteOr(parsed.FoodDebt, 100f) : 100f,
                SleepDebt = parsed.SleepDebt > 0f ? VanillaOwnerImport.FiniteOr(parsed.SleepDebt, 100f) : 100f,
                Tobacco = VanillaOwnerImport.FiniteOr(parsed.TobaccoWhite, 0f),
                TobaccoGreen = VanillaOwnerImport.FiniteOr(parsed.TobaccoGreen, 0f),
                TobaccoBlack = VanillaOwnerImport.FiniteOr(parsed.TobaccoBlack, 0f),
                TobaccoBrown = VanillaOwnerImport.FiniteOr(parsed.TobaccoBrown, 0f),
                Water = VanillaOwnerImport.FiniteOr(parsed.Water, 100f),
                Sleep = VanillaOwnerImport.FiniteOr(parsed.Sleep, 100f),
                Vitamins = VanillaOwnerImport.FiniteOr(parsed.Vitamins, 100f),
                Protein = VanillaOwnerImport.FiniteOr(parsed.Protein, 100f),
                Alcohol = VanillaOwnerImport.FiniteOr(parsed.Alcohol, 0f),
                LastVisitedPort = (short)(parsed.LastVisitedPort >= -1 && parsed.LastVisitedPort <= short.MaxValue
                    ? parsed.LastVisitedPort : -1),
                CurrentCurrency = Math.Max(0, Math.Min(3, parsed.CurrentCurrency)),
            };
            Array.Copy(parsed.PlayerReputation, pendingOwner.Reputation,
                Math.Min(pendingOwner.Reputation.Length, parsed.PlayerReputation.Length));
            Array.Copy(parsed.PlayerCurrency, pendingOwner.Currencies,
                Math.Min(pendingOwner.Currencies.Length, parsed.PlayerCurrency.Length));

            for (int i = 0; i < parsed.Prefabs.Count; i++)
            {
                ParsedSavePrefab sp = parsed.Prefabs[i];
                if (sp == null) continue;
                // Unclaimed belt items exist in private custody, not in any
                // participant's join/bootstrap view before owner registration.
                bool belt = sp.InventorySlot >= 0 && sp.InventorySlot < pendingOwner.BeltItemIds.Length;
                if (sp.InventorySlot >= 0 && sp.InventorySlot < 100 &&
                    (!belt || pendingOwner.BeltItemIds[sp.InventorySlot] != 0))
                    continue;

                uint itemId = sp.InstanceId > 0 && !db.Items.ContainsKey((uint)sp.InstanceId)
                    ? (uint)sp.InstanceId
                    : db.AllocateItemId();
                if (itemId >= db.NextItemId)
                    db.NextItemId = itemId + 1u;
                if (belt) pendingOwner.BeltItemIds[sp.InventorySlot] = itemId;

                Guid deckVesselId = Guid.Empty;
                bool onDeck = !belt && sp.ItemParentObject > 0 && boatByScene.TryGetValue(sp.ItemParentObject, out deckVesselId);
                bool inCrate = !belt && sp.CrateId > 0;
                ItemPlacementKind placement = belt ? ItemPlacementKind.PlayerBelt :
                    (inCrate ? ItemPlacementKind.Container : (onDeck ? ItemPlacementKind.VesselDeck : ItemPlacementKind.WorldShore));

                string sceneKey = belt ? "" : EncodeItemMetadataKey(
                    nonBoatParent: (!onDeck && sp.ItemParentObject > 0) ? sp.ItemParentObject : 0,
                    nonBeltSlot: sp.InventorySlot >= 100 ? sp.InventorySlot : -1);

                // SavePrefabData stores boat-attached position in SaveableObject body-local space,
                // while rotation is world-space at save time. Convert to body-local rotation so
                // ItemRecord always stores canonical body-local (LocalPos, LocalRot).
                Quaternion storedRot = WorldPortCatalog.NormalizeOrIdentity(sp.Rotation);
                if (onDeck && db.Vessels.TryGetValue(deckVesselId, out VesselRecord deckVr) && deckVr != null)
                {
                    Quaternion invVesselRot = WorldPortCatalog.InverseOrIdentity(deckVr.Rot);
                    storedRot = WorldPortCatalog.NormalizeOrIdentity(invVesselRot * storedRot);
                }

                db.Items[itemId] = new ItemRecord
                {
                    ItemId = itemId,
                    PrefabIndex = sp.PrefabIndex,
                    MissionIndex = sp.ItemMissionIndex,
                    IsSold = sp.IsSold,
                    DaysInStorage = sp.DaysInStorage,
                    Placement = placement,
                    VesselId = onDeck ? deckVesselId : Guid.Empty,
                    ParentItemId = inCrate ? (uint)sp.CrateId : 0u,
                    SlotKey = (sp.InventorySlot >= 0 && sp.InventorySlot <= 255) ? (byte)sp.InventorySlot : (byte)0,
                    SceneKey = sceneKey,
                    LocalPos = sp.Position,
                    LocalRot = storedRot,
                    Nailed = sp.IsNailed,
                    Health = sp.ItemHealth,
                    Amount = sp.ItemAmount,
                    ExtraValues = sp.ExtraValues != null ? (float[])sp.ExtraValues.Clone() : new float[5],
                    LastConfirmedKind = onDeck ? SupportAnchorKind.Vessel : SupportAnchorKind.Shore,
                    LastConfirmedVesselId = onDeck ? deckVesselId : Guid.Empty,
                    LastConfirmedSceneKey = sceneKey,
                    LastConfirmedPos = sp.Position,
                    LastConfirmedRot = storedRot,
                };
            }

            if (parsed.PlayerCurrency != null)
            {
                int copyLen = Math.Min(db.ImportedPlayerCurrency.Length, parsed.PlayerCurrency.Length);
                Array.Copy(parsed.PlayerCurrency, db.ImportedPlayerCurrency, copyLen);
            }
            db.ImportedCurrencyClaimed = false;
            VanillaOwnerImport.Capture(db, pendingOwner, parsed.SavedMissions);

            db.PersistSpawnSidecar();
            db.PersistHousesSidecar();
            return true;
        }

        internal static string EncodeItemMetadataKey(int nonBoatParent, int nonBeltSlot)
        {
            if (nonBoatParent <= 0 && nonBeltSlot < 100)
                return "";
            if (nonBoatParent > 0 && nonBeltSlot >= 100)
                return "parent:" + nonBoatParent + ";inv:" + nonBeltSlot;
            if (nonBoatParent > 0)
                return "parent:" + nonBoatParent;
            return "inv:" + nonBeltSlot;
        }

        public static bool TryParse(byte[] rawSaveBytes, out ParsedVanillaSave result, out string error) =>
            TryParseCore(rawSaveBytes, null, null, out result, out error);

        // Only the detached reverse publisher needs to prove the exact typed source list.
        // Ordinary inbound data still uses the permissive projection below.
        internal static bool TryParseNativeCopy(byte[] bytes, string sailListType, string gameAssembly,
            out ParsedVanillaSave result, out string error) =>
            TryParseCore(bytes, sailListType, gameAssembly, out result, out error);

        private static bool TryParseCore(byte[] rawSaveBytes, string sailListType, string gameAssembly,
            out ParsedVanillaSave result, out string error)
        {
            result = null;
            error = null;
            if (!LooksLikeNrbfSave(rawSaveBytes))
            {
                error = "Not a valid BinaryFormatter (NRBF) Sailwind save stream.";
                return false;
            }
            if (rawSaveBytes.Length > MaxSaveBytes)
            {
                error = "Save file exceeds maximum allowed size.";
                return false;
            }

            try
            {
                var reader = new NrbfParser(rawSaveBytes, sailListType != null);
                NrbfInstance root = reader.ParseRoot();
                if (root == null || !root.ClassName.StartsWith("SaveContainer", StringComparison.Ordinal))
                {
                    error = "Root NRBF object is not SaveContainer (got '" + (root != null ? root.ClassName : "null") + "').";
                    return false;
                }

                float rawTime = GetFloat(root, "time", 10.0f);
                float normalizedTime = (float.IsNaN(rawTime) || float.IsInfinity(rawTime) || rawTime < 0f) ? 10.0f : (rawTime % 24f);
                float rawVit = GetFloat(root, "vitamins", 100f);
                float rawProt = GetFloat(root, "protein", 100f);
                var parsed = new ParsedVanillaSave
                {
                    GameDay = GetInt(root, "day", 1),
                    TimeOfDay = normalizedTime,
                    GameVersion = GetInt(root, "gameVersion", 1),
                    LastVisitedPort = GetInt(root, "lastVisitedPort", -1),
                    CurrentCurrency = GetInt(root, "currentCurrency", 0),
                    Food = GetFloat(root, "food", 100f),
                    FoodDebt = GetFloat(root, "foodDebt", 100f),
                    SleepDebt = GetFloat(root, "sleepDebt", 100f),
                    TobaccoWhite = GetFloat(root, "tobaccoWhite", 0f),
                    TobaccoGreen = GetFloat(root, "tobaccoGreen", 0f),
                    TobaccoBlack = GetFloat(root, "tobaccoBlack", 0f),
                    TobaccoBrown = GetFloat(root, "tobaccoBrown", 0f),
                    Water = GetFloat(root, "water", 100f),
                    Sleep = GetFloat(root, "sleep", 100f),
                    Vitamins = rawVit > 0f ? rawVit : 100f,
                    Protein = rawProt > 0f ? rawProt : 100f,
                    Alcohol = GetFloat(root, "alcohol", 0f),
                };

                if (reader.Resolve(GetField(root, "playerCurrency")) is int[] cur && cur.Length > 0)
                {
                    parsed.PlayerCurrency = new int[Math.Max(4, cur.Length)];
                    Array.Copy(cur, parsed.PlayerCurrency, cur.Length);
                }
                if (reader.Resolve(GetField(root, "playerReputation")) is int[] rep && rep.Length > 0)
                {
                    parsed.PlayerReputation = new int[Math.Max(4, rep.Length)];
                    Array.Copy(rep, parsed.PlayerReputation, rep.Length);
                }
                if (reader.Resolve(GetField(root, "currencyRates")) is float[] rates && rates.Length >= 4)
                {
                    parsed.CurrencyRates = rates;
                }
                object rawCooldowns = GetField(root, "itemSpawnerCooldowns");
                var cooldowns = reader.Resolve(rawCooldowns) as float[];
                parsed.HasReadableForageBaseline = root.ClassName == "SaveContainer" &&
                    (rawCooldowns == null || cooldowns != null);
                if (cooldowns != null && cooldowns.Length > 0)
                    parsed.ItemSpawnerCooldowns = cooldowns;

                ObserveNativePorts(reader, root, parsed);

                ExtractStringDictionary(reader, GetField(root, "modData"), parsed.ModData);
                if (reader.Resolve(GetField(root, "savedMissions")) is object[] journal)
                {
                    for (int slot = 0; slot < journal.Length && slot < 5; slot++)
                    {
                        if (!(reader.Resolve(journal[slot]) is NrbfInstance mission)) continue;
                        parsed.SavedMissions.Add(new MissionEntry
                        {
                            MissionIndex = (byte)slot,
                            OriginPort = GetInt(mission, "originPort", 0),
                            DestinationPort = GetInt(mission, "destinationPort", 0),
                            GoodPrefabIndex = GetInt(mission, "goodPrefabIndex", 0),
                            GoodCount = GetInt(mission, "goodCount", 0),
                            TotalPrice = GetInt(mission, "totalPrice", 0),
                            InsuranceLevel = VanillaOwnerImport.FiniteOr(GetFloat(mission, "insuranceLevel", 0f), 0f),
                            Distance = VanillaOwnerImport.FiniteOr(GetFloat(mission, "distance", 0f), 0f),
                            DeliveredGoods = GetInt(mission, "deliveredGoods", 0),
                            DueDay = GetInt(mission, "dueDay", 0),
                        });
                    }
                }

                ExtractListElements(reader, GetField(root, "savedObjects"), elem =>
                {
                    if (!(elem is NrbfInstance inst)) return;
                    object custObj = reader.Resolve(GetField(inst, "customization"));
                    int[] partLayout = Array.Empty<int>();
                    int[] hullColors = Array.Empty<int>();
                    bool hasSailsList = false;
                    NetSailConfiguration[] sails = Array.Empty<NetSailConfiguration>();
                    int serializedMastSlots = -1, serializedSailCount = -1;
                    bool exactSails = false;
                    bool hasPartOptions = false, hasColors = false;
                    int serializedPartCount = -1;
                    if (custObj is NrbfInstance custInst)
                    {
                        serializedMastSlots = (reader.Resolve(GetField(custInst, "masts")) as bool[])?.Length ?? -1;
                        object parts = GetField(custInst, "partActiveOptions");
                        object resolvedParts = reader.Resolve(parts);
                        hasPartOptions = resolvedParts is NrbfInstance || resolvedParts is int[];
                        serializedPartCount = resolvedParts is NrbfInstance options ? GetInt(options, "_size", -1)
                            : resolvedParts is int[] array ? array.Length : -1;
                        partLayout = ExtractIntList(reader, parts); // keep the reader's original reference-depth budget
                        if (reader.Resolve(GetField(custInst, "customColors")) is int[] hc)
                        {
                            hasColors = true;
                            if (hc.Length > 0) hullColors = (int[])hc.Clone();
                        }
                        object sailsField = reader.Resolve(GetField(custInst, "sails"));
                        if (sailsField != null)
                        {
                            hasSailsList = true;
                            // Capacity often exceeds Count. Preserve the authored count independently of the bounded preview.
                            serializedSailCount = sailsField is NrbfInstance list ? GetInt(list, "_size", -1)
                                : sailsField is object[] direct ? direct.Length : -1;
                            if (sailListType != null)
                                exactSails = ObserveNativeSails(reader, sailsField, sailListType, gameAssembly, out serializedSailCount);
                            sails = ExtractSailsList(reader, sailsField);
                        }
                    }
                    int sceneIdx = GetInt(inst, "sceneIndex", -1);
                    string modRig = "";
                    if (sceneIdx > 0 && parsed.ModData.TryGetValue("SEboatSails." + sceneIdx, out string mr) && !string.IsNullOrEmpty(mr))
                        modRig = mr;
                    var obj = new ParsedSaveObject
                    {
                        SceneIndex = sceneIdx,
                        Position = ReadVec3(reader, GetField(inst, "position")),
                        Rotation = ReadQuat(reader, GetField(inst, "rotation")),
                        SinkRotation = ReadQuat(reader, GetField(inst, "sinkRotation")),
                        ExtraSetting = GetBool(inst, "extraSetting", false),
                        ExtraValue = GetFloat(inst, "extraValue", 0f),
                        ExtraValue1 = GetFloat(inst, "extraValue1", 0f),
                        ExtraValue2 = GetFloat(inst, "extraValue2", 0f),
                        HasCustomization = custObj != null,
                        // The detached reader has no mod CLR type hierarchy. A non-null
                        // opaque value is not proof of a boat at a conflicting native ID.
                        HasTypedHullCustomization = custObj is NrbfInstance typedRig &&
                            string.Equals(typedRig.ClassName, "SaveBoatCustomizationData", StringComparison.Ordinal),
                        HasTexture = HasTexture(reader.Resolve(GetField(inst, "texture")) as byte[],
                            (reader.Resolve(GetField(inst, "textures")) as object[])?.Select(reader.Resolve)),
                        SerializedMastSlots = serializedMastSlots,
                        SerializedSailCount = serializedSailCount,
                        SerializedPartCount = serializedPartCount,
                        HasExactNativeSails = exactSails,
                        HasSerializedPartOptions = hasPartOptions,
                        HasSerializedHullColors = hasColors,
                        PartLayout = partLayout,
                        HullColors = hullColors,
                        HasSailsList = hasSailsList,
                        Sails = sails,
                        ModRig = modRig,
                    };
                    if (obj.SceneIndex == 0)
                    {
                        parsed.HasPlayerPose = true;
                        parsed.PlayerPosition = obj.Position;
                        parsed.PlayerRotation = obj.Rotation;
                    }
                    parsed.Objects.Add(obj);
                });

                ExtractListElements(reader, GetField(root, "savedPrefabs"), elem =>
                {
                    if (!(elem is NrbfInstance inst)) return;
                    parsed.Prefabs.Add(new ParsedSavePrefab
                    {
                        PrefabIndex = GetInt(inst, "prefabIndex", 0),
                        Position = ReadVec3(reader, GetField(inst, "position")),
                        Rotation = ReadQuat(reader, GetField(inst, "rotation")),
                        InventorySlot = GetInt(inst, "inventorySlot", -1),
                        CrateId = GetInt(inst, "crateId", 0),
                        IsSold = GetBool(inst, "isSold", true),
                        IsNailed = GetBool(inst, "isNailed", false),
                        ItemHealth = GetFloat(inst, "itemHealth", 0f),
                        ItemAmount = GetFloat(inst, "itemAmount", 0f),
                        ExtraValues = new[]
                        {
                            GetFloat(inst, "extraValue0", 0f),
                            GetFloat(inst, "extraValue1", 0f),
                            GetFloat(inst, "extraValue2", 0f),
                            GetFloat(inst, "extraValue3", 0f),
                            GetFloat(inst, "extraValue4", 0f),
                        },
                        ItemMissionIndex = GetInt(inst, "itemMissionIndex", -1),
                        ItemParentObject = GetInt(inst, "itemParentObject", 0),
                        DaysInStorage = GetInt(inst, "daysInStorage", 0),
                        InstanceId = GetInt(inst, "instanceId", 0),
                    });
                });

                result = parsed;
                return true;
            }
            catch (Exception ex)
            {
                error = "Failed parsing NRBF save stream: " + ex.Message;
                return false;
            }
        }

        private static void ExtractListElements(NrbfParser reader, object listField, Action<object> onItem)
        {
            object resolved = reader.Resolve(listField);
            if (resolved is NrbfInstance listInst)
            {
                int size = GetInt(listInst, "_size", -1);
                object itemsObj = reader.Resolve(GetField(listInst, "_items"));
                if (itemsObj is object[] arr)
                {
                    int limit = size >= 0 ? Math.Min(size, arr.Length) : arr.Length;
                    for (int i = 0; i < limit; i++)
                        onItem(reader.Resolve(arr[i]));
                }
            }
            else if (resolved is object[] directArr)
            {
                for (int i = 0; i < directArr.Length; i++)
                    onItem(reader.Resolve(directArr[i]));
            }
        }

        private static int[] ExtractIntList(NrbfParser reader, object listField)
        {
            object resolved = reader.Resolve(listField);
            if (resolved is int[] direct)
                return direct.Length > 0 ? (int[])direct.Clone() : Array.Empty<int>();
            if (resolved is NrbfInstance listInst)
            {
                int size = GetInt(listInst, "_size", -1);
                if (reader.Resolve(GetField(listInst, "_items")) is int[] items)
                {
                    int count = size >= 0 ? Math.Min(size, items.Length) : items.Length;
                    if (count <= 0) return Array.Empty<int>();
                    var copy = new int[count];
                    Array.Copy(items, copy, count);
                    return copy;
                }
            }
            return Array.Empty<int>();
        }

        private static void ObserveNativePorts(NrbfParser reader, NrbfInstance root, ParsedVanillaSave parsed)
        {
            if (reader.Resolve(GetField(root, "marketsSupply")) is object[] supply)
            {
                parsed.NativeSupply = new float[supply.Length][];
                for (int i = 0; i < supply.Length; i++)
                    parsed.NativeSupply[i] = reader.Resolve(supply[i]) as float[];
            }
            if (reader.Resolve(GetField(root, "marketsKnownPrices")) is object[] prices)
            {
                parsed.NativePriceRows = new int[prices.Length];
                for (int i = 0; i < prices.Length; i++)
                    parsed.NativePriceRows[i] = (reader.Resolve(prices[i]) as object[])?.Length ?? -1;
            }
            parsed.NativeDemandRows = (reader.Resolve(GetField(root, "portDemands")) as object[])?.Length ?? -1;
        }

        // Native List<T> serializes its capacity as _items, but only [0.._size)
        // is enumerated by the game. Never use a normalized/capped count as proof of that list.
        private static bool ObserveNativeSails(NrbfParser reader, object raw, string listType, string gameAssembly,
            out int count)
        {
            count = -1;
            if (!(raw is NrbfInstance list) || list.ClassName != listType ||
                !reader.IsCoreLibrary(list.Definition.LibraryId) ||
                !list.Fields.TryGetValue("_size", out object sizeValue) || !(sizeValue is int size)) return false;
            count = size;
            if (size < 0 || size > VesselManifestDto.MaxSails ||
                !list.Fields.TryGetValue("_items", out object items) || !(reader.Resolve(items) is object[] data) ||
                size > data.Length || !reader.IsSailVector(data, gameAssembly)) return false;
            for (int i = 0; i < size; i++)
            {
                if (!(reader.Resolve(data[i]) is NrbfInstance sail) || sail.ClassName != "SaveSailData" ||
                    !reader.IsLibrary(sail.Definition.LibraryId, gameAssembly) ||
                    !ExactInt(sail, "prefabIndex") || !ExactInt(sail, "mastIndex") || !ExactInt(sail, "sailColor") ||
                    !ExactFloat(sail, "installHeight") || !ExactFloat(sail, "minAngle") || !ExactFloat(sail, "maxAngle") ||
                    !ExactFloat(sail, "health") || !ExactFloat(sail, "scaleY") || !ExactFloat(sail, "scaleZ")) return false;
            }
            return true;
        }

        private static bool ExactInt(NrbfInstance row, string key) =>
            row.Fields.TryGetValue(key, out object v) && v is int;

        private static bool ExactFloat(NrbfInstance row, string key) =>
            row.Fields.TryGetValue(key, out object v) && v is float f && !float.IsNaN(f) && !float.IsInfinity(f);

        private static NetSailConfiguration[] ExtractSailsList(NrbfParser reader, object sailsField)
        {
            var list = new List<NetSailConfiguration>();
            ExtractListElements(reader, sailsField, elem =>
            {
                if (!(elem is NrbfInstance sailInst)) return;
                if (list.Count >= VesselManifestDto.MaxSails) return;
                list.Add(new NetSailConfiguration
                {
                    Prefab = GetInt(sailInst, "prefabIndex", 0),
                    Mast = GetInt(sailInst, "mastIndex", 0),
                    Height = GetFloat(sailInst, "installHeight", 0f),
                    MinAngle = GetFloat(sailInst, "minAngle", 0f),
                    MaxAngle = GetFloat(sailInst, "maxAngle", 0f),
                    Health = GetFloat(sailInst, "health", 100f),
                    Color = GetInt(sailInst, "sailColor", 0),
                    ScaleY = GetFloat(sailInst, "scaleY", 1f),
                    ScaleZ = GetFloat(sailInst, "scaleZ", 1f),
                });
            });
            return list.Count > 0 ? list.ToArray() : Array.Empty<NetSailConfiguration>();
        }

        private static void ExtractStringDictionary(NrbfParser reader, object dictField, Dictionary<string, string> dest)
        {
            object resolved = reader.Resolve(dictField);
            if (!(resolved is NrbfInstance dictInst)) return;

            object kvPairsObj = reader.Resolve(GetField(dictInst, "KeyValuePairs"));
            if (kvPairsObj is object[] kvArr)
            {
                for (int i = 0; i < kvArr.Length; i++)
                {
                    if (!(reader.Resolve(kvArr[i]) is NrbfInstance kvInst)) continue;
                    string key = GetString(reader, kvInst, "key") ?? GetString(reader, kvInst, "Key") ?? GetString(reader, kvInst, "<Key>k__BackingField");
                    string val = GetString(reader, kvInst, "value") ?? GetString(reader, kvInst, "Value") ?? GetString(reader, kvInst, "<Value>k__BackingField");
                    if (key != null)
                        dest[key] = val;
                }
                return;
            }

            object entriesObj = reader.Resolve(GetField(dictInst, "_entries")) ?? reader.Resolve(GetField(dictInst, "entries"));
            if (entriesObj is object[] entryArr)
            {
                for (int i = 0; i < entryArr.Length; i++)
                {
                    if (!(reader.Resolve(entryArr[i]) is NrbfInstance entryInst)) continue;
                    int hash = GetInt(entryInst, "hashCode", -1);
                    if (hash < 0) continue;
                    string key = GetString(reader, entryInst, "key") ?? GetString(reader, entryInst, "Key");
                    string val = GetString(reader, entryInst, "value") ?? GetString(reader, entryInst, "Value");
                    if (key != null)
                        dest[key] = val;
                }
            }
        }

        private static string GetString(NrbfParser reader, NrbfInstance inst, string name)
        {
            object raw = GetField(inst, name);
            if (raw == null) return null;
            return reader.Resolve(raw) as string;
        }

        private static Vector3 ReadVec3(NrbfParser reader, object raw)
        {
            if (reader.Resolve(raw) is NrbfInstance v)
                return new Vector3(GetFloat(v, "x", 0f), GetFloat(v, "y", 0f), GetFloat(v, "z", 0f));
            return Vector3.zero;
        }

        private static Quaternion ReadQuat(NrbfParser reader, object raw)
        {
            if (reader.Resolve(raw) is NrbfInstance q)
                return new Quaternion(GetFloat(q, "x", 0f), GetFloat(q, "y", 0f), GetFloat(q, "z", 0f), GetFloat(q, "w", 1f));
            return Quaternion.identity;
        }

        private static object GetField(NrbfInstance inst, string name)
        {
            if (inst == null) return null;
            if (inst.Fields.TryGetValue(name, out object val)) return val;
            foreach (var kv in inst.Fields)
            {
                if (kv.Key.EndsWith("+" + name, StringComparison.Ordinal))
                    return kv.Value;
            }
            return null;
        }

        private static int GetInt(NrbfInstance inst, string name, int fallback)
        {
            object v = GetField(inst, name);
            if (v is int i) return i;
            if (v is short s) return s;
            if (v is byte b) return b;
            return fallback;
        }

        private static float GetFloat(NrbfInstance inst, string name, float fallback)
        {
            object v = GetField(inst, name);
            if (v is float f) return float.IsNaN(f) || float.IsInfinity(f) ? fallback : f;
            if (v is double d) return double.IsNaN(d) || double.IsInfinity(d) ? fallback : (float)d;
            return fallback;
        }

        private static bool GetBool(NrbfInstance inst, string name, bool fallback)
        {
            object v = GetField(inst, name);
            return v is bool b ? b : fallback;
        }

        private sealed class NrbfParser
        {
            private readonly BinaryReader _br;
            private readonly Dictionary<int, NrbfClassDef> _classDefs = new Dictionary<int, NrbfClassDef>();
            private readonly Dictionary<int, object> _objects = new Dictionary<int, object>();
            private int _rootId;
            private int _recordCount;

            private readonly Dictionary<int, string> _nativeLibraries;
            private readonly Dictionary<object[], int> _nativeSailVectors;
            public NrbfParser(byte[] bytes, bool observeLibraries)
            {
                _br = new BinaryReader(new MemoryStream(bytes, false), Encoding.UTF8);
                if (observeLibraries)
                {
                    _nativeLibraries = new Dictionary<int, string>();
                    _nativeSailVectors = new Dictionary<object[], int>();
                }
            }

            private void ReadLibrary()
            {
                int id = _br.ReadInt32();
                string name = _br.ReadString();
                if (_nativeLibraries != null) _nativeLibraries[id] = name;
            }

            public bool IsLibrary(int id, string name) =>
                _nativeLibraries != null && id > 0 && _nativeLibraries.TryGetValue(id, out string declared) && declared == name;

            public bool IsCoreLibrary(int id) => id == 0 || IsLibrary(id, typeof(List<>).Assembly.FullName);

            public bool IsSailVector(object[] data, string assembly) =>
                _nativeSailVectors.TryGetValue(data, out int id) && IsLibrary(id, assembly);

            public object Resolve(object value)
            {
                int hops = 0;
                while (value is NrbfRef r && hops++ < 16)
                {
                    if (!_objects.TryGetValue(r.Id, out value))
                        return null;
                }
                return value;
            }

            public NrbfInstance ParseRoot()
            {
                while (_br.BaseStream.Position < _br.BaseStream.Length)
                {
                    if (++_recordCount > MaxRecords)
                        throw new InvalidDataException("NRBF stream exceeded maximum record count.");

                    byte recordType = _br.ReadByte();
                    if (recordType == 11) // MessageEnd
                        break;

                    ReadTopOrValueRecord(recordType, out int nullRun);
                    if (nullRun > 0)
                        throw new InvalidDataException("Unexpected top-level null run in NRBF stream.");
                }

                return Resolve(new NrbfRef(_rootId)) as NrbfInstance;
            }

            private object ReadValueSlot(ref int pendingNulls)
            {
                if (pendingNulls > 0)
                {
                    pendingNulls--;
                    return null;
                }

                while (true)
                {
                    if (++_recordCount > MaxRecords)
                        throw new InvalidDataException("NRBF stream exceeded maximum record count.");

                    byte recordType = _br.ReadByte();
                    if (recordType == 12) // BinaryLibrary can appear right before a class/array value
                    {
                        ReadLibrary();
                        continue;
                    }

                    object val = ReadTopOrValueRecord(recordType, out int nullRun);
                    if (nullRun > 1)
                        pendingNulls = nullRun - 1;
                    return val;
                }
            }

            private object ReadTopOrValueRecord(byte recordType, out int nullRun)
            {
                nullRun = 0;
                switch (recordType)
                {
                    case 0: // SerializedStreamHeader
                        _rootId = _br.ReadInt32();
                        _br.ReadInt32(); // headerId
                        _br.ReadInt32(); // majorVersion
                        _br.ReadInt32(); // minorVersion
                        return null;

                    case 12: // BinaryLibrary
                        ReadLibrary();
                        return null;

                    case 1: // ClassWithId
                    {
                        int objectId = _br.ReadInt32();
                        int metadataId = _br.ReadInt32();
                        if (!_classDefs.TryGetValue(metadataId, out NrbfClassDef def))
                            throw new InvalidDataException("Unknown NRBF metadataId " + metadataId);
                        return ReadClassInstance(objectId, def);
                    }

                    case 2: // SystemClassWithMembers
                    case 3: // ClassWithMembers
                        throw new NotSupportedException("Un-typed NRBF ClassWithMembers record is not supported.");

                    case 4: // SystemClassWithMembersAndTypes
                    {
                        NrbfClassDef def = ReadClassAndTypes(out int objectId, hasLibraryId: false);
                        _classDefs[objectId] = def;
                        return ReadClassInstance(objectId, def);
                    }

                    case 5: // ClassWithMembersAndTypes
                    {
                        NrbfClassDef def = ReadClassAndTypes(out int objectId, hasLibraryId: true);
                        _classDefs[objectId] = def;
                        return ReadClassInstance(objectId, def);
                    }

                    case 6: // BinaryObjectString
                    {
                        int objectId = _br.ReadInt32();
                        string str = _br.ReadString();
                        _objects[objectId] = str;
                        return str;
                    }

                    case 7: // BinaryArray
                        return ReadBinaryArray();

                    case 8: // MemberPrimitiveTyped
                    {
                        byte primType = _br.ReadByte();
                        return ReadPrimitive(primType);
                    }

                    case 9: // MemberReference
                        return new NrbfRef(_br.ReadInt32());

                    case 10: // ObjectNull
                        nullRun = 1;
                        return null;

                    case 13: // ObjectNullMultiple256
                        nullRun = _br.ReadByte();
                        return null;

                    case 14: // ObjectNullMultiple
                        nullRun = _br.ReadInt32();
                        if (nullRun < 0 || nullRun > MaxArrayLen)
                            throw new InvalidDataException("Invalid NRBF null count.");
                        return null;

                    case 15: // ArraySinglePrimitive
                    {
                        int objectId = _br.ReadInt32();
                        int length = _br.ReadInt32();
                        byte primType = _br.ReadByte();
                        int maxPrimitiveLen = primType == 2 ? MaxSaveBytes : MaxArrayLen;
                        if (length < 0 || length > maxPrimitiveLen)
                            throw new InvalidDataException("NRBF primitive array length out of bounds: " + length);
                        object arr = ReadPrimitiveArray(primType, length);
                        _objects[objectId] = arr;
                        return arr;
                    }

                    case 16: // ArraySingleObject
                    case 17: // ArraySingleString
                    {
                        int objectId = _br.ReadInt32();
                        int length = _br.ReadInt32();
                        if (length < 0 || length > MaxArrayLen)
                            throw new InvalidDataException("NRBF array length out of bounds: " + length);
                        long remaining = _br.BaseStream.Length - _br.BaseStream.Position;
                        if (length > 0 && remaining < 1)
                            throw new InvalidDataException("Unexpected EOF reading NRBF array.");
                        if (remaining < 5 && length > Math.Max(1L, remaining / 2) * 255L)
                            throw new InvalidDataException("NRBF array length exceeds remaining stream capacity: " + length);
                        var arr = new object[length];
                        _objects[objectId] = arr;
                        int pendingNulls = 0;
                        for (int i = 0; i < length; i++)
                        {
                            if (pendingNulls > 0)
                            {
                                pendingNulls--;
                                continue;
                            }
                            arr[i] = ReadValueSlot(ref pendingNulls);
                            if (pendingNulls > length - i - 1)
                                throw new InvalidDataException("NRBF null run exceeds array bounds.");
                        }
                        if (pendingNulls != 0)
                            throw new InvalidDataException("NRBF trailing null run after array.");
                        return arr;
                    }

                    default:
                        throw new InvalidDataException("Unknown NRBF record type: " + recordType);
                }
            }

            private NrbfClassDef ReadClassAndTypes(out int objectId, bool hasLibraryId)
            {
                objectId = _br.ReadInt32();
                string name = _br.ReadString();
                int memberCount = _br.ReadInt32();
                if (memberCount < 0 || memberCount > 4096)
                    throw new InvalidDataException("Invalid NRBF member count: " + memberCount);

                var fieldNames = new string[memberCount];
                for (int i = 0; i < memberCount; i++)
                    fieldNames[i] = _br.ReadString();

                var binTypes = new byte[memberCount];
                for (int i = 0; i < memberCount; i++)
                    binTypes[i] = _br.ReadByte();

                var addInfos = new object[memberCount];
                for (int i = 0; i < memberCount; i++)
                    addInfos[i] = ReadAdditionalTypeInfo(binTypes[i]);

                int libraryId = hasLibraryId ? _br.ReadInt32() : 0;
                return new NrbfClassDef
                {
                    Name = name,
                    LibraryId = libraryId,
                    FieldNames = fieldNames,
                    BinaryTypes = binTypes,
                    AdditionalInfos = addInfos,
                };
            }

            private object ReadAdditionalTypeInfo(byte binaryType) => ReadAdditionalTypeInfo(binaryType, out _);

            private object ReadAdditionalTypeInfo(byte binaryType, out int libraryId)
            {
                libraryId = 0;
                switch (binaryType)
                {
                    case 0: // Primitive
                    case 7: // PrimitiveArray
                        return _br.ReadByte();
                    case 3: // SystemClass
                        return _br.ReadString();
                    case 4: // Class
                    {
                        string typeName = _br.ReadString();
                        libraryId = _br.ReadInt32();
                        return typeName;
                    }
                    default:
                        return null;
                }
            }

            private NrbfInstance ReadClassInstance(int objectId, NrbfClassDef def)
            {
                var inst = new NrbfInstance { Definition = def };
                if (objectId > 0)
                    _objects[objectId] = inst;

                int pendingNulls = 0;
                for (int i = 0; i < def.FieldNames.Length; i++)
                {
                    byte bt = def.BinaryTypes[i];
                    object val;
                    if (bt == 0)
                    {
                        if (pendingNulls > 0)
                            throw new InvalidDataException("NRBF null run crossed into primitive field.");
                        val = ReadPrimitive((byte)def.AdditionalInfos[i]);
                    }
                    else
                    {
                        val = ReadValueSlot(ref pendingNulls);
                    }
                    inst.Fields[def.FieldNames[i]] = val;
                }
                if (pendingNulls != 0)
                    throw new InvalidDataException("NRBF null run crossed class boundary.");
                return inst;
            }

            private object ReadBinaryArray()
            {
                int objectId = _br.ReadInt32();
                byte arrayType = _br.ReadByte();
                int rank = _br.ReadInt32();
                if (rank < 1 || rank > 8)
                    throw new InvalidDataException("Invalid NRBF array rank: " + rank);

                long total = 1;
                for (int r = 0; r < rank; r++)
                {
                    int len = _br.ReadInt32();
                    if (len < 0 || len > MaxSaveBytes)
                        throw new InvalidDataException("Invalid NRBF array dimension: " + len);
                    total *= len;
                    if (total > MaxSaveBytes)
                        throw new InvalidDataException("NRBF array total elements out of bounds.");
                }

                // SingleOffset=3, JaggedOffset=4, RectangularOffset=5 carry lowerBounds[rank]
                if (arrayType >= 3 && arrayType <= 5)
                {
                    for (int r = 0; r < rank; r++)
                        _br.ReadInt32();
                }

                byte elemBinaryType = _br.ReadByte();
                object elemAddInfo = ReadAdditionalTypeInfo(elemBinaryType, out int elementLibraryId);

                int maxLen = elemBinaryType == 0 && (byte)elemAddInfo == 2 ? MaxSaveBytes : MaxArrayLen;
                if (total > maxLen)
                    throw new InvalidDataException("NRBF array total elements out of bounds.");

                int count = (int)total;
                if (elemBinaryType == 0)
                {
                    object primArr = ReadPrimitiveArray((byte)elemAddInfo, count);
                    _objects[objectId] = primArr;
                    return primArr;
                }

                long remaining = _br.BaseStream.Length - _br.BaseStream.Position;
                if (count > 0 && remaining < 1)
                    throw new InvalidDataException("Unexpected EOF reading NRBF binary array.");
                if (remaining < 5 && count > Math.Max(1L, remaining / 2) * 255L)
                    throw new InvalidDataException("NRBF binary array exceeds remaining stream capacity.");

                var arr = new object[count];
                _objects[objectId] = arr;
                if (_nativeSailVectors != null && arrayType == 0 && rank == 1 && elemBinaryType == 4 &&
                    elemAddInfo is string elementName && elementName == "SaveSailData")
                    _nativeSailVectors.Add(arr, elementLibraryId);
                int pendingNulls = 0;
                for (int i = 0; i < count; i++)
                {
                    if (pendingNulls > 0)
                    {
                        pendingNulls--;
                        continue;
                    }
                    arr[i] = ReadValueSlot(ref pendingNulls);
                    if (pendingNulls > count - i - 1)
                        throw new InvalidDataException("NRBF null run exceeds array bounds.");
                }
                if (pendingNulls != 0)
                    throw new InvalidDataException("NRBF trailing null run after binary array.");
                return arr;
            }

            private static int PrimitiveByteSize(byte primType)
            {
                switch (primType)
                {
                    case 1:
                    case 2:
                    case 10:
                    case 17:
                        return 1;
                    case 3:
                    case 7:
                    case 14:
                        return 2;
                    case 8:
                    case 11:
                    case 15:
                        return 4;
                    case 6:
                    case 9:
                    case 12:
                    case 13:
                    case 16:
                        return 8;
                    default:
                        return 1;
                }
            }

            private object ReadPrimitiveArray(byte primType, int length)
            {
                long remaining = _br.BaseStream.Length - _br.BaseStream.Position;
                long required = (long)length * PrimitiveByteSize(primType);
                if (required < 0 || required > remaining)
                    throw new InvalidDataException("NRBF primitive array exceeds remaining stream bytes: " + length);

                switch (primType)
                {
                    case 2: // Byte
                        return _br.ReadBytes(length);
                    case 8: // Int32
                    {
                        var a = new int[length];
                        for (int i = 0; i < length; i++) a[i] = _br.ReadInt32();
                        return a;
                    }
                    case 11: // Single
                    {
                        var a = new float[length];
                        for (int i = 0; i < length; i++) a[i] = _br.ReadSingle();
                        return a;
                    }
                    case 6: // Double
                    {
                        var a = new double[length];
                        for (int i = 0; i < length; i++) a[i] = _br.ReadDouble();
                        return a;
                    }
                    case 1: // Boolean
                    {
                        var a = new bool[length];
                        for (int i = 0; i < length; i++) a[i] = _br.ReadBoolean();
                        return a;
                    }
                    default:
                    {
                        var a = new object[length];
                        for (int i = 0; i < length; i++) a[i] = ReadPrimitive(primType);
                        return a;
                    }
                }
            }

            private object ReadPrimitive(byte primType)
            {
                switch (primType)
                {
                    case 1: return _br.ReadBoolean();
                    case 2: return _br.ReadByte();
                    case 3: return _br.ReadChar();
                    case 5: return _br.ReadString(); // Decimal as string
                    case 6: return _br.ReadDouble();
                    case 7: return _br.ReadInt16();
                    case 8: return _br.ReadInt32();
                    case 9: return _br.ReadInt64();
                    case 10: return _br.ReadSByte();
                    case 11: return _br.ReadSingle();
                    case 12: return _br.ReadInt64(); // TimeSpan ticks
                    case 13: return _br.ReadUInt64(); // DateTime binary
                    case 14: return _br.ReadUInt16();
                    case 15: return _br.ReadUInt32();
                    case 16: return _br.ReadUInt64();
                    case 17: return null;
                    case 18: return _br.ReadString();
                    default:
                        throw new InvalidDataException("Unknown NRBF primitive type: " + primType);
                }
            }
        }
    }
}
