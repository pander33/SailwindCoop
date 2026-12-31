using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    public readonly struct VesselSpawnPlan
    {
        public readonly Vector3 RealPos;
        public readonly Quaternion Rot;
        public readonly bool AnchorSet;
        public readonly float AnchorLength;
        public readonly bool NeedsInitialDockMooring;
        public readonly bool UsedPierBerth;
        public readonly int PortIndex;
        public readonly WorldDatabase.StarterPierBerth PierBerth;

        public VesselSpawnPlan(
            Vector3 realPos,
            Quaternion rot,
            bool anchorSet,
            float anchorLength,
            bool needsInitialDockMooring,
            bool usedPierBerth,
            int portIndex,
            WorldDatabase.StarterPierBerth pierBerth = default)
        {
            RealPos = realPos;
            Rot = rot;
            AnchorSet = anchorSet;
            AnchorLength = anchorLength;
            NeedsInitialDockMooring = needsInitialDockMooring;
            UsedPierBerth = usedPierBerth;
            PortIndex = portIndex;
            PierBerth = pierBerth;
        }
    }

    /// <summary>
    /// Single authoritative vessel spawn/placement service shared by starter spawns,
    /// shipyard purchases, idle-starter restores, and harbour recoveries.
    /// Guarantees consistent pier-first -> harbour-anchorage placement, hull clearance,
    /// and initial mooring/anchor flags across all spawn paths.
    /// </summary>
    public static class VesselSpawnService
    {
        public const float DefaultAnchorageAnchorLength = 0.35f;
        public const float PierBerthOccupancyRadius = 6.5f;
        public const float SurveyedPortMatchRadiusMeters = 650f;

        internal readonly struct HarbourAnchorageSpec
        {
            public readonly int PortIndex;
            public readonly int Region;
            public readonly Vector3 Origin;
            public readonly Vector3 Waterward;
            public readonly Vector3 Lateral;
            public readonly float[] ColOffsets;
            public readonly float BaseDist;
            public readonly float RowStep;
            public readonly float WaterlineY;
            public readonly Quaternion DefaultRot;

            public HarbourAnchorageSpec(
                int portIndex,
                int region,
                Vector3 origin,
                Vector3 waterward,
                Vector3 lateral,
                float[] colOffsets,
                float baseDist,
                float rowStep,
                float waterlineY,
                Quaternion defaultRot)
            {
                PortIndex = portIndex;
                Region = region;
                Origin = origin;
                Waterward = waterward;
                Lateral = lateral;
                ColOffsets = colOffsets;
                BaseDist = baseDist;
                RowStep = rowStep;
                WaterlineY = waterlineY;
                DefaultRot = defaultRot;
            }

            internal const int RowCount = 25;

            internal Vector3 CandidateAt(int row, int column)
            {
                Vector3 position = Origin + Waterward * (BaseDist + RowStep * row) + Lateral * ColOffsets[column];
                position.y = WaterlineY;
                return position;
            }

            internal Vector3 FallbackPosition()
            {
                Vector3 position = Origin + Waterward * Math.Max(36f, BaseDist + RowStep);
                position.y = WaterlineY;
                return position;
            }
        }

        private sealed class PortBerthGroup
        {
            public readonly int PortIndex;
            public readonly int Region;
            public readonly WorldDatabase.StarterPierBerth[] Berths;

            public PortBerthGroup(int portIndex, int region, WorldDatabase.StarterPierBerth[] berths)
            {
                PortIndex = portIndex;
                Region = region;
                Berths = berths;
            }
        }

        private const string PortBerthsResourceName = "SailwindCoop.WorldServer.Data.port-berths.json";

        private static readonly WorldDatabase.StarterPierBerth[] NeverdinBerths;
        private static readonly WorldDatabase.StarterPierBerth[] CrabBeachBerths;
        private static readonly WorldDatabase.StarterPierBerth[] SirenSongBerths;
        private static readonly PortBerthGroup[] SurveyedPortBerths;
        private static readonly HarbourAnchorageSpec[] SurveyedAnchorages;
        private static readonly PortBerthGroup[] AllSurveyedPortBerths;
        private static readonly HarbourAnchorageSpec[] AllSurveyedAnchorages;

        /// <summary>Total number of Sailwind ports loaded from embedded port-berths.json.</summary>
        public static int TotalCatalogPorts { get; }

        static VesselSpawnService()
        {
            string json = ReadEmbeddedPortBerthsJson();
            var root = SimpleJson.ParseObject(json);
            if (!root.TryGetValue("ports", out object portsRaw) || !(portsRaw is List<object> portList))
                throw new InvalidDataException("Embedded port-berths.json is missing 'ports' array.");

            var activeGroups = new List<PortBerthGroup>();
            var activeAnchorages = new List<HarbourAnchorageSpec>();
            var allGroups = new List<PortBerthGroup>();
            var allAnchorages = new List<HarbourAnchorageSpec>();
            var allBerthsByPort = new Dictionary<int, WorldDatabase.StarterPierBerth[]>();

            for (int i = 0; i < portList.Count; i++)
            {
                if (!(portList[i] is Dictionary<string, object> pObj)) continue;
                int portIndex = SimpleJson.GetInt(pObj, "portIndex", -1);
                int region = SimpleJson.GetInt(pObj, "region", 0);
                bool activeForSpawn = SimpleJson.GetBool(pObj, "activeForSpawn", false);

                WorldDatabase.StarterPierBerth[] berths = ParseBerths(pObj);
                allBerthsByPort[portIndex] = berths;

                if (berths.Length > 0)
                    allGroups.Add(new PortBerthGroup(portIndex, region, berths));

                HarbourAnchorageSpec? parsedAnchorage = null;
                if (pObj.TryGetValue("anchorage", out object anchRaw) && anchRaw is Dictionary<string, object> aObj)
                {
                    var spec = ParseAnchorage(portIndex, region, aObj);
                    parsedAnchorage = spec;
                    allAnchorages.Add(spec);
                }

                if (!activeForSpawn) continue;

                if (berths.Length > 0)
                    activeGroups.Add(new PortBerthGroup(portIndex, region, berths));

                if (parsedAnchorage.HasValue)
                    activeAnchorages.Add(parsedAnchorage.Value);
            }

            TotalCatalogPorts = allBerthsByPort.Count;
            SurveyedPortBerths = activeGroups.ToArray();
            SurveyedAnchorages = activeAnchorages.ToArray();
            AllSurveyedPortBerths = allGroups.ToArray();
            AllSurveyedAnchorages = allAnchorages.ToArray();

            NeverdinBerths = allBerthsByPort.TryGetValue(2, out var nb) ? nb : Array.Empty<WorldDatabase.StarterPierBerth>();
            CrabBeachBerths = allBerthsByPort.TryGetValue(11, out var cb) ? cb : Array.Empty<WorldDatabase.StarterPierBerth>();
            SirenSongBerths = allBerthsByPort.TryGetValue(18, out var sb) ? sb : Array.Empty<WorldDatabase.StarterPierBerth>();
        }

        private static string ReadEmbeddedPortBerthsJson()
        {
            var asm = typeof(VesselSpawnService).Assembly;
            using (Stream stream = asm.GetManifestResourceStream(PortBerthsResourceName))
            {
                if (stream == null)
                    throw new InvalidOperationException("Missing embedded resource: " + PortBerthsResourceName);
                using (var reader = new StreamReader(stream, Encoding.UTF8))
                    return reader.ReadToEnd();
            }
        }

        private static WorldDatabase.StarterPierBerth[] ParseBerths(Dictionary<string, object> portObj)
        {
            if (!portObj.TryGetValue("berths", out object raw) || !(raw is List<object> list) || list.Count == 0)
                return Array.Empty<WorldDatabase.StarterPierBerth>();

            var result = new List<WorldDatabase.StarterPierBerth>(list.Count);
            for (int i = 0; i < list.Count; i++)
            {
                if (!(list[i] is Dictionary<string, object> b)) continue;
                result.Add(ParseBerthSpecFromJson(b).ToBerth());
            }
            return result.ToArray();
        }

        internal static PierBerthSpec ParseBerthSpecFromJson(Dictionary<string, object> b)
        {
            Vector3 boatPos = b.ContainsKey("boatPos") ? ReadVector3(b, "boatPos") : ReadVector3(b, "pos");
            Quaternion boatRot = b.ContainsKey("boatRot") ? ReadQuaternion(b, "boatRot") : ReadQuaternion(b, "rot");
            Vector3? playerPos = b.ContainsKey("playerPos") ? (Vector3?)ReadVector3(b, "playerPos") : null;
            Quaternion? playerRot = b.ContainsKey("playerRot") ? (Quaternion?)ReadQuaternion(b, "playerRot") : null;
            string first = b.ContainsKey("firstBollard")
                ? SimpleJson.GetString(b, "firstBollard", "")
                : SimpleJson.GetString(b, "bollardA", "");
            string second = b.ContainsKey("secondBollard")
                ? SimpleJson.GetString(b, "secondBollard", "")
                : SimpleJson.GetString(b, "bollardB", "");
            return new PierBerthSpec(boatPos, boatRot, first, second, playerPos, playerRot);
        }

        internal static AnchorageSpec ParseAnchorageSpecFromJson(Dictionary<string, object> a)
        {
            Vector3 origin = ReadVector3(a, "origin");
            Vector3 waterward = ReadVector3(a, "waterward");
            Vector3 lateral = ReadVector3(a, "lateral");
            float waterlineY = ReadFloat(a, "waterlineY", -0.6f);
            Quaternion rot = a.ContainsKey("defaultRot") ? ReadQuaternion(a, "defaultRot") : ReadQuaternion(a, "rot");
            float[] colOffsets = a.ContainsKey("colOffsets") ? ReadFloatArray(a, "colOffsets") : null;
            float baseDist = ReadFloat(a, "baseDist", 0f);
            float rowSpacing = a.ContainsKey("rowStep")
                ? ReadFloat(a, "rowStep", 28f)
                : ReadFloat(a, "rowSpacing", 30f);
            int columns = SimpleJson.GetInt(a, "columns", colOffsets != null && colOffsets.Length > 0 ? colOffsets.Length : 4);
            float colSpacing = ReadFloat(a, "colSpacing", 28f);
            return new AnchorageSpec(origin, waterward, lateral, waterlineY, rot, columns, colSpacing, rowSpacing, baseDist, colOffsets);
        }

        private static HarbourAnchorageSpec ParseAnchorage(int portIndex, int region, Dictionary<string, object> a)
        {
            AnchorageSpec spec = ParseAnchorageSpecFromJson(a);
            if (spec.Waterward.sqrMagnitude < 0.01f)
                throw new InvalidDataException("Embedded port-berths.json port " + portIndex + " has degenerate anchorage waterward vector.");
            Vector3 waterward = NormalizeFlatOrDefault(spec.Waterward, new Vector3(0f, 0f, -1f));
            Vector3 lateral = spec.Lateral.sqrMagnitude >= 0.01f ? spec.Lateral.normalized : spec.Lateral;
            return new HarbourAnchorageSpec(
                portIndex, region, spec.Origin, waterward, lateral,
                spec.ResolveColOffsets(), spec.BaseDist, spec.RowSpacing, spec.WaterlineY,
                NormalizeOrIdentity(spec.Rot));
        }

        private static float ToFloat(object val, float fallback = 0f)
        {
            if (val == null) return fallback;
            if (val is float f) return f;
            if (val is double d) return (float)d;
            if (val is long l) return l;
            if (val is int i) return i;
            if (val is string s && float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed))
                return parsed;
            return fallback;
        }

        private static float ReadFloat(Dictionary<string, object> map, string key, float fallback = 0f)
            => map != null && map.TryGetValue(key, out object v) ? ToFloat(v, fallback) : fallback;

        private static float[] ReadFloatArray(Dictionary<string, object> map, string key)
        {
            if (map == null || !map.TryGetValue(key, out object raw) || !(raw is List<object> list))
                return Array.Empty<float>();
            var arr = new float[list.Count];
            for (int i = 0; i < list.Count; i++) arr[i] = ToFloat(list[i]);
            return arr;
        }

        private static Vector3 ReadVector3(Dictionary<string, object> map, string key)
        {
            float[] arr = ReadFloatArray(map, key);
            return arr.Length >= 3 ? new Vector3(arr[0], arr[1], arr[2]) : Vector3.zero;
        }

        private static Quaternion ReadQuaternion(Dictionary<string, object> map, string key)
        {
            float[] arr = ReadFloatArray(map, key);
            return arr.Length >= 4 ? NormalizeOrIdentity(new Quaternion(arr[0], arr[1], arr[2], arr[3])) : Quaternion.identity;
        }

        public static int GetStarterPortIndexForRegion(int region)
        {
            if (region == 1) return 11; // Crab Beach
            if (region == 2) return 18; // Siren Song
            return 2;                   // Neverdin
        }

        public static bool IsStarterHullPrefab(int prefabIndex, VesselCatalogService vesselCatalog = null)
            => (vesselCatalog ?? VesselCatalogService.Default).IsStarterHullPrefab(prefabIndex);

        public static float GetHullAnchorageClearance(int prefabIndex, VesselCatalogService vesselCatalog = null)
            => (vesselCatalog ?? VesselCatalogService.Default).GetHullAnchorageClearance(prefabIndex);

        public static WorldDatabase.StarterPierBerth[] GetRegionStarterBerths(int region)
        {
            if (region == 1) return CrabBeachBerths;
            if (region == 2) return SirenSongBerths;
            return NeverdinBerths;
        }

        public static WorldDatabase.StarterPierBerth[] GetAllPortPierBerths(int portIndex)
        {
            for (int i = 0; i < AllSurveyedPortBerths.Length; i++)
            {
                if (AllSurveyedPortBerths[i].PortIndex == portIndex)
                    return AllSurveyedPortBerths[i].Berths;
            }
            return Array.Empty<WorldDatabase.StarterPierBerth>();
        }

        public static WorldDatabase.StarterPierBerth[] GetPortPierBerths(int portIndex)
        {
            for (int i = 0; i < SurveyedPortBerths.Length; i++)
            {
                if (SurveyedPortBerths[i].PortIndex == portIndex)
                    return SurveyedPortBerths[i].Berths;
            }
            return Array.Empty<WorldDatabase.StarterPierBerth>();
        }

        public static bool HasSurveyedAnchorage(int portIndex)
        {
            for (int i = 0; i < SurveyedAnchorages.Length; i++)
                if (SurveyedAnchorages[i].PortIndex == portIndex) return true;
            return false;
        }

        public static bool HasSurveyedPort(int portIndex)
        {
            for (int i = 0; i < SurveyedPortBerths.Length; i++)
                if (SurveyedPortBerths[i].PortIndex == portIndex) return true;
            return HasSurveyedAnchorage(portIndex);
        }

        /// <summary>
        /// Resolves any surveyed pier berth (starter or shipyard) from a vessel's authoritative spawn pose.
        /// Used by both server diagnostics and client initial dock mooring.
        /// </summary>
        public static bool TryIdentifyPierBerth(Vector3 realPos, out WorldDatabase.StarterPierBerth berth) =>
            TryIdentifyPierBerth(realPos, out berth, null);

        internal static bool TryIdentifyPierBerth(Vector3 realPos, out WorldDatabase.StarterPierBerth berth,
            IEnumerable<PierBerthSpec> extras)
        {
            berth = default;
            bool found = false;
            const float maxOffset = PierBerthOccupancyRadius / 2f;
            float maxOffsetSq = maxOffset * maxOffset;
            for (int g = 0; g < AllSurveyedPortBerths.Length; g++)
            {
                WorldDatabase.StarterPierBerth[] berths = AllSurveyedPortBerths[g].Berths;
                for (int i = 0; i < berths.Length; i++)
                {
                    float dx = realPos.x - berths[i].BoatPos.x;
                    float dz = realPos.z - berths[i].BoatPos.z;
                    if (dx * dx + dz * dz <= maxOffsetSq)
                    {
                        berth = berths[i];
                        maxOffsetSq = dx * dx + dz * dz;
                        found = true;
                    }
                }
            }
            if (extras != null)
            {
                foreach (var spec in extras)
                {
                    float dx = realPos.x - spec.Pos.x;
                    float dz = realPos.z - spec.Pos.z;
                    float dist = dx * dx + dz * dz;
                    if (float.IsNaN(dist) || dist > maxOffsetSq || (found && dist == maxOffsetSq)) continue;
                    berth = spec.ToBerth();
                    maxOffsetSq = dist;
                    found = true;
                }
            }
            return found;
        }

        public static bool HasAnySurveyedAnchorage(int portIndex)
        {
            foreach (var grid in AllSurveyedAnchorages)
                if (grid.PortIndex == portIndex) return true;
            return false;
        }

        public static bool HasAnySurveyedBerth(int portIndex) => GetAllPortPierBerths(portIndex).Length != 0;

        public static PierBerthSpec[] GetAllSurveyedBerths(int portIndex)
            => Array.ConvertAll(GetAllPortPierBerths(portIndex), b => new PierBerthSpec(
                b.BoatPos, b.BoatRot, b.FirstBollard, b.SecondBollard, b.PlayerDockPos, b.PlayerDockRot));

        public static bool TryFindFreePierBerth(WorldDatabase db, int portIndex,
            out WorldDatabase.StarterPierBerth berth, Vector3? avoidShowcasePos = null,
            float avoidRadius = 0f, PortCatalogService portCatalog = null,
            Guid excludeVesselId = default, float clearanceMeters = 0f,
            VesselCatalogService vesselCatalog = null)
            => TryFindPierBerth(db, portIndex, out berth, out _, out _, excludeVesselId,
                clearanceMeters, portCatalog, new Showcases(avoidShowcasePos), avoidRadius, vesselCatalog);

        internal static float PierOccupancyRadiusForClearance(float clearanceMeters) =>
            clearanceMeters > 18.5f ? 14f : PierBerthOccupancyRadius;

        // A shipyard can have both the requested display hull and a separate vanilla starter.
        private readonly struct Showcases
        {
            internal readonly Vector3? Display, Starter;

            internal Showcases(Vector3? display, Vector3? starter = null)
            {
                Display = display;
                Starter = starter;
            }

            internal bool Occupies(Vector3 candidate, float radius) =>
                (Display.HasValue && HorizontalDistSq(Display.Value, candidate) < radius * radius) ||
                (Starter.HasValue && HorizontalDistSq(Starter.Value, candidate) < radius * radius);
        }

        internal static bool TryGetUnownedStarterShowcasePos(WorldDatabase db, int portIndex, out Vector3 showcasePos)
        {
            showcasePos = Vector3.zero;
            if (db == null) return false;
            ushort starterBoatIndex;
            WorldDatabase.StarterPierBerth[] starterBerths;
            if (portIndex == 2) { starterBoatIndex = 10; starterBerths = NeverdinBerths; }
            else if (portIndex == 11) { starterBoatIndex = 90; starterBerths = CrabBeachBerths; }
            else if (portIndex == 18) { starterBoatIndex = 40; starterBerths = SirenSongBerths; }
            else return false;
            if (starterBerths == null || starterBerths.Length == 0 || db.VesselByBoatIndex.ContainsKey(starterBoatIndex))
                return false;
            showcasePos = starterBerths[0].BoatPos;
            return true;
        }

        internal static bool TryFindFreePierBerthForAdmin(WorldDatabase db, int portIndex,
            out WorldDatabase.StarterPierBerth berth, out int berthIndex, out string unavailableReason,
            Guid excludeVesselId, float clearanceMeters, PortCatalogService portCatalog,
            VesselCatalogService vesselCatalog)
            => TryFindPierBerth(db, portIndex, out berth, out berthIndex, out unavailableReason,
                excludeVesselId, clearanceMeters, portCatalog,
                TryGetUnownedStarterShowcasePos(db, portIndex, out var starter) ? new Showcases(starter) : default,
                7.5f, vesselCatalog);

        private static bool TryFindPierBerth(WorldDatabase db, int portIndex,
            out WorldDatabase.StarterPierBerth berth, out int berthIndex, out string unavailableReason,
            Guid excludeVesselId, float clearanceMeters, PortCatalogService portCatalog,
            Showcases showcases, float avoidRadius, VesselCatalogService vesselCatalog)
        {
            berth = default;
            berthIndex = -1;
            unavailableReason = clearanceMeters > 23f ? "pier_too_small" : "pier_occupied";
            if (db == null || clearanceMeters > 23f) return false;

            float radius = PierOccupancyRadiusForClearance(clearanceMeters);
            float effectiveAvoid = avoidRadius > 0f ? Math.Max(avoidRadius, radius) : 0f;
            var berths = portCatalog?.GetAllBerthsForPort(portIndex) ?? GetAllSurveyedBerths(portIndex);
            for (int i = 0; i < berths.Count; i++)
            {
                Vector3 candidate = berths[i].Pos;
                if (effectiveAvoid > 0f && showcases.Occupies(candidate, effectiveAvoid)) continue;
                if (IsPierPoseOccupied(db, candidate, radius, excludeVesselId, vesselCatalog)) continue;
                berthIndex = i;
                berth = berths[i].ToBerth();
                unavailableReason = "";
                return true;
            }
            return false;
        }

        public static bool TryFindFreeStarterPierBerth(WorldDatabase db, int region, out WorldDatabase.StarterPierBerth berth)
            => TryFindFreePierBerth(db, GetStarterPortIndexForRegion(region), out berth);

        public static Vector3 FindHarbourAnchoragePose(WorldDatabase db, int region)
            => FindPortHarbourAnchoragePose(db, GetStarterPortIndexForRegion(region), 18f, out _);

        public sealed class PierBerthSpec
        {
            public readonly Vector3 Pos;
            public readonly Quaternion Rot;
            public readonly string BollardA;
            public readonly string BollardB;

            // Clients only need the vessel position and the names of the dock objects.
            internal byte[] EncodeDock()
            {
                using (var buffer = new MemoryStream())
                using (var writer = new BinaryWriter(buffer, Encoding.UTF8, true))
                {
                    writer.Write(Pos.x);
                    writer.Write(Pos.y);
                    writer.Write(Pos.z);
                    writer.Write(BollardA);
                    writer.Write(BollardB);
                    return buffer.ToArray();
                }
            }

            internal static PierBerthSpec DecodeDock(byte[] data)
            {
                using (var reader = new BinaryReader(new MemoryStream(data, false), Encoding.UTF8))
                {
                    var pos = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
                    return new PierBerthSpec(pos, Quaternion.identity, reader.ReadString(), reader.ReadString());
                }
            }

            private readonly Vector3? _dockPos;
            private readonly Quaternion? _dockRot;

            public WorldDatabase.StarterPierBerth ToBerth() =>
                new WorldDatabase.StarterPierBerth(Pos, Rot, _dockPos ?? Vector3.zero, _dockRot ?? Quaternion.identity, BollardA, BollardB);

            public PierBerthSpec(Vector3 pos, Quaternion rot, string bollardA, string bollardB,
                Vector3? dockPos = null, Quaternion? dockRot = null)
            {
                Pos = pos;
                Rot = rot;
                BollardA = bollardA ?? "";
                BollardB = bollardB ?? "";
                _dockPos = dockPos;
                _dockRot = dockRot;
            }
        }

        public sealed class AnchorageSpec
        {
            public readonly Vector3 Origin;
            public readonly Vector3 Waterward;
            public readonly Vector3 Lateral;
            public readonly float WaterlineY;
            public readonly Quaternion Rot;
            public readonly int Columns;
            public readonly float ColSpacing;
            public readonly float RowSpacing;
            public readonly float BaseDist;
            public readonly float[] ColOffsets;

            public AnchorageSpec(
                Vector3 origin,
                Vector3 waterward,
                Vector3 lateral,
                float waterlineY,
                Quaternion rot,
                int columns,
                float colSpacing,
                float rowSpacing,
                float baseDist = 0f,
                float[] colOffsets = null)
            {
                Origin = origin;
                Waterward = waterward;
                Lateral = lateral;
                WaterlineY = waterlineY;
                Rot = rot;
                Columns = Math.Max(1, columns);
                ColSpacing = colSpacing > 1f ? colSpacing : 28f;
                RowSpacing = rowSpacing > 1f ? rowSpacing : 30f;
                BaseDist = baseDist >= 0f && !float.IsNaN(baseDist) && !float.IsInfinity(baseDist) ? baseDist : 0f;
                ColOffsets = colOffsets != null && colOffsets.Length > 0 ? (float[])colOffsets.Clone() : null;
            }

            internal float[] ResolveColOffsets()
            {
                if (ColOffsets != null && ColOffsets.Length > 0)
                    return ColOffsets;
                int cols = Math.Max(1, Columns);
                var offsets = new float[cols];
                float halfSpan = (cols - 1) * 0.5f * ColSpacing;
                for (int c = 0; c < cols; c++)
                    offsets[c] = -halfSpan + c * ColSpacing;
                return offsets;
            }
        }

        public static PierBerthSpec[] GetSurveyedBerths(int portIndex)
        {
            for (int i = 0; i < SurveyedPortBerths.Length; i++)
            {
                if (SurveyedPortBerths[i].PortIndex == portIndex)
                {
                    WorldDatabase.StarterPierBerth[] src = SurveyedPortBerths[i].Berths;
                    var res = new PierBerthSpec[src.Length];
                    for (int b = 0; b < src.Length; b++)
                        res[b] = new PierBerthSpec(src[b].BoatPos, src[b].BoatRot, src[b].FirstBollard, src[b].SecondBollard, src[b].PlayerDockPos, src[b].PlayerDockRot);
                    return res;
                }
            }
            return Array.Empty<PierBerthSpec>();
        }

        public static bool TryGetSurveyedAnchorage(int portIndex, out AnchorageSpec spec)
        {
            for (int i = 0; i < SurveyedAnchorages.Length; i++)
            {
                if (SurveyedAnchorages[i].PortIndex == portIndex)
                {
                    HarbourAnchorageSpec a = SurveyedAnchorages[i];
                    float colSpacing = a.ColOffsets != null && a.ColOffsets.Length >= 2
                        ? Math.Abs(a.ColOffsets[1] - a.ColOffsets[0])
                        : 28f;
                    spec = new AnchorageSpec(
                        a.Origin,
                        a.Waterward,
                        a.Lateral,
                        a.WaterlineY,
                        a.DefaultRot,
                        a.ColOffsets != null ? a.ColOffsets.Length : 4,
                        colSpacing,
                        a.RowStep,
                        a.BaseDist,
                        a.ColOffsets);
                    return true;
                }
            }
            spec = null;
            return false;
        }

        public static bool TryFindSurveyedAnchoragePose(
            WorldDatabase db,
            int portIndex,
            float clearanceMeters,
            out Vector3 pose,
            out Quaternion defaultRot,
            Vector3? avoidPos = null,
            Guid excludeVesselId = default,
            PortCatalogService portCatalog = null,
            VesselCatalogService vesselCatalog = null)
            => TryFindAnchoragePose(db, portIndex, clearanceMeters, out pose, out defaultRot,
                new Showcases(avoidPos), excludeVesselId, portCatalog, vesselCatalog, allowOverflow: false);

        // The survey API intentionally returns the fixed fallback even on a full grid.
        // Admin operations require a free point and may not extend the survey.
        internal static bool TryFindFreeAdminAnchorage(WorldDatabase db, int portIndex, float clearance,
            out Vector3 pose, out Quaternion rotation, Guid excludeVesselId, PortCatalogService ports,
            VesselCatalogService vessels)
        {
            var avoid = TryGetUnownedStarterShowcasePos(db, portIndex, out var starter) ? new Showcases(starter) : default;
            return TryFindAnchoragePose(db, portIndex, clearance, out pose, out rotation, avoid,
                       excludeVesselId, ports, vessels, allowOverflow: false) &&
                   IsAnchoragePoseClear(db, pose, clearance, avoid, excludeVesselId, vessels);
        }

        private static bool TryFindAnchoragePose(WorldDatabase db, int portIndex, float clearanceMeters,
            out Vector3 pose, out Quaternion defaultRot, Showcases avoidPos, Guid excludeVesselId,
            PortCatalogService portCatalog, VesselCatalogService vesselCatalog, bool allowOverflow)
        {
            HarbourAnchorageSpec grid;
            if (portCatalog != null && portCatalog.TryGetCustomAnchorageForPort(portIndex, out AnchorageSpec customSpec) && customSpec != null)
                grid = ResolveCustomAnchorageGrid(portIndex, customSpec);
            else
            {
                int index = Array.FindIndex(AllSurveyedAnchorages, a => a.PortIndex == portIndex);
                if (index < 0)
                {
                    pose = Vector3.zero;
                    defaultRot = Quaternion.identity;
                    return false;
                }
                grid = AllSurveyedAnchorages[index];
            }
            pose = ScanAnchorageGrid(db, grid, clearanceMeters, avoidPos, excludeVesselId, vesselCatalog, allowOverflow);
            defaultRot = grid.DefaultRot;
            if (WorldServerHost.IsReasonablePos(pose)) return true;
            pose = Vector3.zero;
            defaultRot = Quaternion.identity;
            return false;
        }

        internal static HarbourAnchorageSpec ResolveCustomAnchorageGrid(int portIndex, AnchorageSpec spec) =>
            new HarbourAnchorageSpec(
                portIndex, 0, spec.Origin,
                NormalizeFlatOrDefault(spec.Waterward, new Vector3(0f, 0f, -1f)),
                NormalizeFlatOrDefault(spec.Lateral, new Vector3(1f, 0f, 0f)),
                spec.ResolveColOffsets(), spec.BaseDist, spec.RowSpacing, spec.WaterlineY, NormalizeOrIdentity(spec.Rot));

        private static Vector3 NormalizeFlatOrDefault(Vector3 v, Vector3 fallback)
        {
            v.y = 0f;
            float sq = v.x * v.x + v.z * v.z;
            if (sq < 1e-6f || float.IsNaN(sq) || float.IsInfinity(sq))
                return fallback;
            float inv = 1f / (float)Math.Sqrt(sq);
            return new Vector3(v.x * inv, 0f, v.z * inv);
        }

        public static Vector3 FindPortHarbourAnchoragePose(
            WorldDatabase db,
            int portIndex,
            float clearanceMeters,
            out Quaternion defaultRot,
            Vector3? avoidPos = null,
            Guid excludeVesselId = default,
            PortCatalogService portCatalog = null)
        {
            if (TryFindSurveyedAnchoragePose(db, portIndex, clearanceMeters, out Vector3 pose, out defaultRot, avoidPos, excludeVesselId, portCatalog))
                return pose;

            // Fall back to starter harbour anchorage for the port's region only when explicitly requested
            // via region helper; otherwise caller should use local clearance near the port.
            int region = 0;
            if (portCatalog != null ? portCatalog.TryGetPort(portIndex, out PortCatalogEntry port) : WorldPortCatalog.TryGetPort(portIndex, out port))
                region = port.Region;
            if (TryFindSurveyedAnchoragePose(db, GetStarterPortIndexForRegion(region), clearanceMeters, out pose, out defaultRot, avoidPos, excludeVesselId, portCatalog))
                return pose;

            defaultRot = Quaternion.identity;
            return Vector3.zero;
        }

        /// <summary>
        /// Plans a starter boat spawn (initial world, new player spawn, late claim, or idle-starter restore).
        /// Pier berth first (moored, anchor stowed) -> surveyed harbour anchorage (anchored, not moored).
        /// </summary>
        public static VesselSpawnPlan PlanStarterSpawn(WorldDatabase db, int region, int prefabIndex = 10, PortCatalogService portCatalog = null)
            => PlanStarterSpawn(db, region, prefabIndex, portCatalog, null, reserveShowcase: false);

        internal static VesselSpawnPlan PlanStarterSpawn(WorldDatabase db, int region, int prefabIndex,
            PortCatalogService portCatalog, VesselCatalogService vesselCatalog, bool reserveShowcase)
        {
            int clampedRegion = Math.Max(0, Math.Min(2, region));
            int portIndex = GetStarterPortIndexForRegion(clampedRegion);
            WorldDatabase.StarterPierBerth primary = GetRegionStarterBerths(clampedRegion)[0];
            return PlanAtPort(
                db,
                portIndex,
                prefabIndex,
                primary.BoatPos,
                primary.BoatRot,
                allowPierBerth: true,
                avoidShowcasePos: reserveShowcase && TryGetUnownedStarterShowcasePos(db, portIndex, out var starter)
                    ? new Showcases(starter) : default,
                portCatalog: portCatalog,
                vesselCatalog: vesselCatalog);
        }

        /// <summary>
        /// Plans a purchased boat spawn using the exact same pier-first -> harbour-anchorage pipeline
        /// as starter boats. At surveyed ports, uses free pier berths first (NeedsInitialDockMooring=true,
        /// AnchorSet=false), then surveyed harbour anchorage (AnchorSet=true). At unsurveyed ports
        /// (e.g. Gold Rock City before pier survey or modded ports), finds a non-overlapping berth near
        /// the shipyard away from the unpurchased showcase hull with AnchorSet=true.
        /// </summary>
        public static VesselSpawnPlan PlanPurchaseSpawn(
            WorldDatabase db,
            int prefabIndex,
            int regionHint,
            Vector3 requestedSpawnPos,
            Quaternion requestedSpawnRot,
            PortCatalogService portCatalog = null,
            VesselCatalogService vesselCatalog = null)
        {
            _ = regionHint;
            Vector3 clampedPos = new Vector3(
                requestedSpawnPos.x,
                Math.Max(-5f, Math.Min(25f, requestedSpawnPos.y)),
                requestedSpawnPos.z);
            Quaternion safeRot = NormalizeOrIdentity(requestedSpawnRot);

            int portIndex = -1;
            bool foundPort = portCatalog != null
                ? portCatalog.FindNearestPort(clampedPos, out PortCatalogEntry nearestPort, out float distMeters)
                : WorldPortCatalog.FindNearestPort(clampedPos, out nearestPort, out distMeters);
            if (foundPort && distMeters <= SurveyedPortMatchRadiusMeters)
            {
                portIndex = nearestPort.PortIndex;
            }

            // Only share Berth 0 with a starter prefab (#10/#40/#90) when that vanilla scene hull is already
            // tracked/owned in the world database (so it is not sitting unowned with a FOR SALE sign).
            // Unowned showcase hulls (including starter hulls at non-start regions and #20/#30/#50/#70/#80/#252)
            // remain visible at their FOR SALE berth, so never spawn a purchased clone on top of them.
            bool starterHull = IsStarterHullPrefab(prefabIndex, vesselCatalog);
            bool ownedVanillaStarter = starterHull &&
                db != null && prefabIndex > 0 && prefabIndex <= ushort.MaxValue &&
                db.VesselByBoatIndex.ContainsKey((ushort)prefabIndex);
            Vector3? avoidShowcase = ownedVanillaStarter ? (Vector3?)null : clampedPos;
            Vector3? starterShowcase = TryGetUnownedStarterShowcasePos(db, portIndex, out var starterPos)
                ? (Vector3?)starterPos : null;
            // A port center is a lookup hint, not a second display hull.
            if (starterShowcase.HasValue && (starterHull || (foundPort && clampedPos.x == nearestPort.X && clampedPos.z == nearestPort.Z)))
                avoidShowcase = null;
            bool surveyed = portIndex >= 0 && (HasSurveyedPort(portIndex) ||
                (portCatalog != null && (portCatalog.GetBerthsForPort(portIndex).Count > 0 || portCatalog.HasSurveyedAnchorage(portIndex))));

            return PlanAtPort(
                db,
                portIndex,
                prefabIndex,
                clampedPos,
                safeRot,
                allowPierBerth: surveyed,
                avoidShowcasePos: new Showcases(avoidShowcase, starterShowcase),
                portCatalog: portCatalog,
                vesselCatalog: vesselCatalog);
        }

        /// <summary>
        /// Plans a harbour recovery or teleport at a specific port.
        /// Prefers a free surveyed pier berth (moored, anchor stowed) whenever the hull fits;
        /// falls back to the surveyed harbour anchorage (anchored), then clear water near the port.
        /// </summary>
        public static VesselSpawnPlan PlanRecoveryAnchorage(
            WorldDatabase db,
            PortCatalogEntry port,
            int prefabIndex,
            float fallbackY,
            Quaternion rot,
            Guid excludeVesselId = default,
            PortCatalogService portCatalog = null,
            VesselCatalogService vesselCatalog = null)
        {
            float clearance = GetHullAnchorageClearance(prefabIndex, vesselCatalog);
            Quaternion safeRot = NormalizeOrIdentity(rot);

            // 1. Free surveyed pier berth first (avoiding unowned FOR SALE starter showcase hull on Berth 0).
            var avoidShowcase = TryGetUnownedStarterShowcasePos(db, port.PortIndex, out Vector3 showcasePos)
                ? new Showcases(showcasePos) : default;
            if (TryFindPierBerth(db, port.PortIndex, out WorldDatabase.StarterPierBerth pierBerth,
                    out _, out _, excludeVesselId, clearance, portCatalog, avoidShowcase, 7.5f, vesselCatalog))
            {
                return new VesselSpawnPlan(
                    pierBerth.BoatPos,
                    pierBerth.BoatRot,
                    anchorSet: false,
                    anchorLength: 0f,
                    needsInitialDockMooring: true,
                    usedPierBerth: true,
                    portIndex: port.PortIndex,
                    pierBerth: pierBerth);
            }

            // 2. Surveyed open-water harbour anchorage when pier berths are full, absent, or hull is too large.
            if (TryFindAnchoragePose(db, port.PortIndex, clearance, out Vector3 anchoragePos, out Quaternion defaultRot,
                    avoidShowcase, excludeVesselId, portCatalog, vesselCatalog, allowOverflow: true))
            {
                return new VesselSpawnPlan(
                    anchoragePos,
                    safeRot == Quaternion.identity ? defaultRot : safeRot,
                    anchorSet: true,
                    anchorLength: DefaultAnchorageAnchorLength,
                    needsInitialDockMooring: false,
                    usedPierBerth: false,
                    portIndex: port.PortIndex);
            }

            // 3. Ports without an anchorage grid: fall back to clear water near their surveyed berth if available.
            IReadOnlyList<PierBerthSpec> allBerths = portCatalog?.GetAllBerthsForPort(port.PortIndex) ?? GetAllSurveyedBerths(port.PortIndex);
            if (allBerths != null && allBerths.Count > 0)
            {
                Vector3 waterAnchor = allBerths[0].Pos;
                Vector3 clearNearBerth = FindClearBerthNear(db, waterAnchor, clearance, avoidPos: avoidShowcase, excludeVesselId: excludeVesselId, vesselCatalog: vesselCatalog);
                return new VesselSpawnPlan(
                    clearNearBerth,
                    safeRot == Quaternion.identity ? allBerths[0].Rot : safeRot,
                    anchorSet: true,
                    anchorLength: DefaultAnchorageAnchorLength,
                    needsInitialDockMooring: false,
                    usedPierBerth: false,
                    portIndex: port.PortIndex);
            }

            float safeFallbackY = !float.IsNaN(fallbackY) && !float.IsInfinity(fallbackY) ? fallbackY : 0f;
            Vector3 fallbackPos = FindClearBerthNear(db, new Vector3(port.X, safeFallbackY, port.Z), clearance, excludeVesselId: excludeVesselId, vesselCatalog: vesselCatalog);
            return new VesselSpawnPlan(
                fallbackPos,
                safeRot,
                anchorSet: true,
                anchorLength: DefaultAnchorageAnchorLength,
                needsInitialDockMooring: false,
                usedPierBerth: false,
                portIndex: port.PortIndex);
        }

        /// <summary>
        /// Single factory that creates a durable VesselRecord from a VesselSpawnPlan for both
        /// starter vessels and purchased vessels.
        /// </summary>
        public static VesselRecord CreateVesselRecord(
            Guid vesselId,
            ushort boatIndex,
            uint generation,
            int prefabIndex,
            Guid ownerCrewId,
            Guid originalOwnerPlayerId,
            int purchasePriceGold,
            VesselSpawnPlan plan,
            bool isStarterVessel = false,
            byte starterRegion = 0,
            bool starterSetPending = false)
        {
            return new VesselRecord
            {
                VesselId = vesselId,
                BoatIndex = boatIndex,
                Generation = Math.Max(1u, generation),
                PrefabIndex = prefabIndex,
                OwnerCrewId = ownerCrewId,
                OriginalOwnerPlayerId = originalOwnerPlayerId,
                PurchasePriceGold = purchasePriceGold,
                RealPos = plan.RealPos,
                Rot = plan.Rot,
                AnchorSet = plan.AnchorSet,
                AnchorHeld = false,
                AnchorLength = plan.AnchorSet ? plan.AnchorLength : 0f,
                NeedsInitialDockMooring = plan.NeedsInitialDockMooring,
                StarterSetPending = starterSetPending,
                IsStarterVessel = isStarterVessel,
                StarterRegion = starterRegion,
                HasLeftStarterHarbour = false,
                SimState = VesselSimState.Parked,
            };
        }

        /// <summary>
        /// Applies a VesselSpawnPlan to an existing VesselRecord (e.g. restoring a stored vessel
        /// or replacing an untouched starter vessel).
        /// </summary>
        public static void ApplySpawnPlacement(VesselRecord vr, VesselSpawnPlan plan)
        {
            if (vr == null) return;
            vr.RealPos = plan.RealPos;
            vr.Rot = plan.Rot;
            vr.LinearVel = Vector3.zero;
            vr.AngularVel = Vector3.zero;
            vr.AnchorSet = plan.AnchorSet;
            vr.AnchorHeld = false;
            vr.AnchorLength = plan.AnchorSet ? plan.AnchorLength : 0f;
            vr.NeedsInitialDockMooring = plan.NeedsInitialDockMooring;
            vr.Moorings.Clear();
            vr.SimState = VesselSimState.Parked;
            vr.AssignedBubbleId = 0u;
        }

        public static Vector3 FindClearBerthNear(
            WorldDatabase db,
            Vector3 anchorPos,
            float minClearance = 18f,
            Vector3? avoidPos = null,
            Guid excludeVesselId = default,
            VesselCatalogService vesselCatalog = null)
            => FindClearBerthNear(db, anchorPos, minClearance, new Showcases(avoidPos), excludeVesselId, vesselCatalog);

        private static Vector3 FindClearBerthNear(WorldDatabase db, Vector3 anchorPos, float minClearance,
            Showcases avoidPos, Guid excludeVesselId, VesselCatalogService vesselCatalog)
        {
            float[] radii = { Math.Max(22f, minClearance + 4f), 34f, 48f, 64f, 84f };
            for (int r = 0; r < radii.Length; r++)
            {
                float radius = radii[r];
                for (int a = 0; a < 12; a++)
                {
                    double rad = a * (Math.PI / 6.0);
                    Vector3 candidate = new Vector3(
                        anchorPos.x + (float)(Math.Cos(rad) * radius),
                        anchorPos.y,
                        anchorPos.z + (float)(Math.Sin(rad) * radius));
                    if (IsAnchoragePoseClear(db, candidate, minClearance, avoidPos, excludeVesselId, vesselCatalog))
                        return candidate;
                }
            }
            var fallback = new Vector3(anchorPos.x + Math.Max(26f, minClearance + 8f), anchorPos.y, anchorPos.z + Math.Max(26f, minClearance + 8f));
            return ClearAnchorageFallback(db, fallback, Vector3.right, minClearance, avoidPos, excludeVesselId, vesselCatalog);
        }

        // The survey API returns a fixed last-resort point when its grid is exhausted.
        // A live placement cannot assume that point (often row 1, column 0) is free.
        private static Vector3 ClearAnchorageFallback(WorldDatabase db, Vector3 candidate, Vector3 direction, float clearance,
            Showcases avoidPos, Guid excludeVesselId, VesselCatalogService vesselCatalog)
        {
            if (IsAnchoragePoseClear(db, candidate, clearance, avoidPos, excludeVesselId, vesselCatalog))
                return candidate;

            // Find the first gap along this waterline in a single sorted pass. Reserve
            // the bounding square of each nearby hull, including a rounding margin.
            var blocked = new List<Vector2>();
            void Reserve(Vector3 pos, float radius)
            {
                float dx = pos.x - candidate.x, dz = pos.z - candidate.z;
                // Allow for rounding at both edges and at the perpendicular tangent
                // when converting a diagonal displacement back to world coordinates.
                radius += .25f;
                if (Math.Abs(dx * direction.z - dz * direction.x) < radius)
                {
                    float along = dx * direction.x + dz * direction.z;
                    blocked.Add(new Vector2(along - radius, along + radius));
                }
            }
            if (avoidPos.Display.HasValue) Reserve(avoidPos.Display.Value, clearance);
            if (avoidPos.Starter.HasValue) Reserve(avoidPos.Starter.Value, clearance);
            if (db != null)
                foreach (var other in db.Vessels.Values)
                {
                    if (other == null || other.IsStored || (excludeVesselId != Guid.Empty && other.VesselId == excludeVesselId))
                        continue;
                    Reserve(other.RealPos, Math.Max(clearance, GetHullAnchorageClearance(other.PrefabIndex, vesselCatalog)));
                }
            blocked.Sort((a, b) => a.x.CompareTo(b.x));
            float distance = 0;
            foreach (var interval in blocked)
            {
                if (interval.x > distance) break;
                distance = Math.Max(distance, interval.y);
            }
            return candidate + direction * distance;
        }

        private static VesselSpawnPlan PlanAtPort(
            WorldDatabase db,
            int portIndex,
            int prefabIndex,
            Vector3 fallbackPos,
            Quaternion fallbackRot,
            bool allowPierBerth,
            Showcases avoidShowcasePos,
            PortCatalogService portCatalog = null,
            VesselCatalogService vesselCatalog = null)
        {
            float clearance = GetHullAnchorageClearance(prefabIndex, vesselCatalog);

            // 1. Surveyed pier berth first (same for starter and purchased vessels).
            if (allowPierBerth && portIndex >= 0 &&
                TryFindPierBerth(db, portIndex, out WorldDatabase.StarterPierBerth pierBerth,
                    out _, out _, default, clearance, portCatalog, avoidShowcasePos, 7.5f, vesselCatalog))
            {
                return new VesselSpawnPlan(
                    pierBerth.BoatPos,
                    pierBerth.BoatRot,
                    anchorSet: false,
                    anchorLength: 0f,
                    needsInitialDockMooring: true,
                    usedPierBerth: true,
                    portIndex: portIndex,
                    pierBerth: pierBerth);
            }

            // 2. Surveyed open-water harbour anchorage when pier berths are full or not requested.
            if (portIndex >= 0 &&
                TryFindAnchoragePose(db, portIndex, clearance, out Vector3 anchoragePos, out Quaternion defaultRot,
                    avoidShowcasePos, default, portCatalog, vesselCatalog, allowOverflow: true))
            {
                return new VesselSpawnPlan(
                    anchoragePos,
                    fallbackRot == Quaternion.identity ? defaultRot : fallbackRot,
                    anchorSet: true,
                    anchorLength: DefaultAnchorageAnchorLength,
                    needsInitialDockMooring: false,
                    usedPierBerth: false,
                    portIndex: portIndex);
            }

            // 3. Unsurveyed port fallback (e.g. modded ports).
            Vector3 finalPos = FindClearBerthNear(db, fallbackPos, clearance, avoidShowcasePos, default, vesselCatalog);
            return new VesselSpawnPlan(
                finalPos,
                fallbackRot,
                anchorSet: true,
                anchorLength: DefaultAnchorageAnchorLength,
                needsInitialDockMooring: false,
                usedPierBerth: false,
                portIndex: portIndex);
        }

        private static Vector3 ScanAnchorageGrid(
            WorldDatabase db,
            HarbourAnchorageSpec spec,
            float clearanceMeters,
            Showcases avoidPos,
            Guid excludeVesselId,
            VesselCatalogService vesselCatalog,
            bool allowOverflow)
        {
            for (int row = 0; row < HarbourAnchorageSpec.RowCount; row++)
            {
                for (int c = 0; c < spec.ColOffsets.Length; c++)
                {
                    Vector3 candidate = spec.CandidateAt(row, c);
                    if (IsAnchoragePoseClear(db, candidate, clearanceMeters, avoidPos, excludeVesselId, vesselCatalog))
                        return candidate;
                }
            }
            var fallback = spec.FallbackPosition();
            return allowOverflow
                ? ClearAnchorageFallback(db, fallback, spec.Waterward, clearanceMeters, avoidPos, excludeVesselId, vesselCatalog)
                : fallback;
        }

        private static bool IsAnchoragePoseClear(
            WorldDatabase db,
            Vector3 candidate,
            float clearanceMeters,
            Showcases avoidPos,
            Guid excludeVesselId,
            VesselCatalogService vesselCatalog = null)
        {
            if (avoidPos.Occupies(candidate, clearanceMeters))
                return false;
            if (db == null) return true;
            foreach (var v in db.Vessels.Values)
            {
                if (v == null || v.IsStored || (excludeVesselId != Guid.Empty && v.VesselId == excludeVesselId))
                    continue;
                float required = Math.Max(clearanceMeters, GetHullAnchorageClearance(v.PrefabIndex, vesselCatalog));
                if (HorizontalDistSq(v.RealPos, candidate) < required * required)
                    return false;
            }
            return true;
        }

        private static bool IsPierPoseOccupied(WorldDatabase db, Vector3 candidate, float incomingRadius,
            Guid excludeVesselId = default, VesselCatalogService vesselCatalog = null)
        {
            if (db == null) return false;
            foreach (var v in db.Vessels.Values)
            {
                if (v == null || v.IsStored || (excludeVesselId != Guid.Empty && v.VesselId == excludeVesselId)) continue;
                float existingRadius = PierOccupancyRadiusForClearance(GetHullAnchorageClearance(v.PrefabIndex, vesselCatalog));
                float required = Math.Max(incomingRadius, existingRadius);
                if (HorizontalDistSq(v.RealPos, candidate) < required * required)
                    return true;
            }
            return false;
        }

        private static float HorizontalDistSq(Vector3 a, Vector3 b)
        {
            float dx = a.x - b.x;
            float dz = a.z - b.z;
            return dx * dx + dz * dz;
        }

        private static Quaternion NormalizeOrIdentity(Quaternion q)
        {
            float sq = q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w;
            if (float.IsNaN(sq) || float.IsInfinity(sq) || sq < 0.01f)
                return Quaternion.identity;
            return q.normalized;
        }
    }
}
