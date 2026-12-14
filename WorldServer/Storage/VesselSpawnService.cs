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

        private readonly struct HarbourAnchorageSpec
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
            var allBerthsByPort = new Dictionary<int, WorldDatabase.StarterPierBerth[]>();

            for (int i = 0; i < portList.Count; i++)
            {
                if (!(portList[i] is Dictionary<string, object> pObj)) continue;
                int portIndex = SimpleJson.GetInt(pObj, "portIndex", -1);
                int region = SimpleJson.GetInt(pObj, "region", 0);
                bool activeForSpawn = SimpleJson.GetBool(pObj, "activeForSpawn", false);

                WorldDatabase.StarterPierBerth[] berths = ParseBerths(pObj);
                allBerthsByPort[portIndex] = berths;

                if (!activeForSpawn) continue;

                if (berths.Length > 0)
                    activeGroups.Add(new PortBerthGroup(portIndex, region, berths));

                if (pObj.TryGetValue("anchorage", out object anchRaw) && anchRaw is Dictionary<string, object> aObj)
                {
                    activeAnchorages.Add(ParseAnchorage(portIndex, region, aObj));
                }
            }

            TotalCatalogPorts = allBerthsByPort.Count;
            SurveyedPortBerths = activeGroups.ToArray();
            SurveyedAnchorages = activeAnchorages.ToArray();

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
                Vector3 boatPos = ReadVector3(b, "boatPos");
                Quaternion boatRot = ReadQuaternion(b, "boatRot");
                Vector3 playerPos = ReadVector3(b, "playerPos");
                Quaternion playerRot = ReadQuaternion(b, "playerRot");
                string first = SimpleJson.GetString(b, "firstBollard", "");
                string second = SimpleJson.GetString(b, "secondBollard", "");
                result.Add(new WorldDatabase.StarterPierBerth(boatPos, boatRot, playerPos, playerRot, first, second));
            }
            return result.ToArray();
        }

        private static HarbourAnchorageSpec ParseAnchorage(int portIndex, int region, Dictionary<string, object> a)
        {
            Vector3 origin = ReadVector3(a, "origin");
            Vector3 waterward = ReadVector3(a, "waterward");
            Vector3 lateral = ReadVector3(a, "lateral");
            if (waterward.sqrMagnitude < 0.01f)
                throw new InvalidDataException("Embedded port-berths.json port " + portIndex + " has degenerate anchorage waterward vector.");
            waterward = waterward.normalized;
            if (lateral.sqrMagnitude >= 0.01f)
                lateral = lateral.normalized;
            float[] colOffsets = ReadFloatArray(a, "colOffsets");
            float baseDist = ReadFloat(a, "baseDist", 35f);
            float rowStep = ReadFloat(a, "rowStep", 28f);
            float waterlineY = ReadFloat(a, "waterlineY", -0.6f);
            Quaternion defaultRot = NormalizeOrIdentity(ReadQuaternion(a, "defaultRot"));
            return new HarbourAnchorageSpec(portIndex, region, origin, waterward, lateral, colOffsets, baseDist, rowStep, waterlineY, defaultRot);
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

        public static bool IsStarterHullPrefab(int prefabIndex)
            => prefabIndex == 10 || prefabIndex == 40 || prefabIndex == 90;

        public static float GetHullAnchorageClearance(int prefabIndex)
        {
            switch (prefabIndex)
            {
                case 30: // Ganja
                case 70: // Jong
                    return 28f;
                case 20: // Sanbuq
                case 50: // Brig
                case 80: // Junk
                    return 22f;
                default:
                    return 18f;
            }
        }

        public static WorldDatabase.StarterPierBerth[] GetRegionStarterBerths(int region)
        {
            if (region == 1) return CrabBeachBerths;
            if (region == 2) return SirenSongBerths;
            return NeverdinBerths;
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
        public static bool TryIdentifyPierBerth(Vector3 realPos, out WorldDatabase.StarterPierBerth berth)
        {
            const float maxOffset = PierBerthOccupancyRadius / 2f;
            float maxOffsetSq = maxOffset * maxOffset;
            for (int g = 0; g < SurveyedPortBerths.Length; g++)
            {
                WorldDatabase.StarterPierBerth[] berths = SurveyedPortBerths[g].Berths;
                for (int i = 0; i < berths.Length; i++)
                {
                    float dx = realPos.x - berths[i].BoatPos.x;
                    float dz = realPos.z - berths[i].BoatPos.z;
                    if (dx * dx + dz * dz <= maxOffsetSq)
                    {
                        berth = berths[i];
                        return true;
                    }
                }
            }
            berth = default;
            return false;
        }

        public static bool TryFindFreePierBerth(
            WorldDatabase db,
            int portIndex,
            out WorldDatabase.StarterPierBerth berth,
            Vector3? avoidShowcasePos = null,
            float avoidRadius = 0f)
        {
            berth = default;
            if (db == null) return false;
            WorldDatabase.StarterPierBerth[] berths = GetPortPierBerths(portIndex);
            if (berths.Length == 0) return false;

            float occSq = PierBerthOccupancyRadius * PierBerthOccupancyRadius;
            float avoidSq = avoidRadius > 0f ? avoidRadius * avoidRadius : 0f;
            for (int i = 0; i < berths.Length; i++)
            {
                Vector3 candidate = berths[i].BoatPos;
                if (avoidShowcasePos.HasValue && avoidSq > 0f)
                {
                    float sdx = avoidShowcasePos.Value.x - candidate.x;
                    float sdz = avoidShowcasePos.Value.z - candidate.z;
                    if (sdx * sdx + sdz * sdz < avoidSq)
                        continue;
                }
                if (!IsPoseOccupied(db, candidate, occSq))
                {
                    berth = berths[i];
                    return true;
                }
            }
            return false;
        }

        public static bool TryFindFreeStarterPierBerth(WorldDatabase db, int region, out WorldDatabase.StarterPierBerth berth)
            => TryFindFreePierBerth(db, GetStarterPortIndexForRegion(region), out berth);

        public static Vector3 FindHarbourAnchoragePose(WorldDatabase db, int region)
            => FindPortHarbourAnchoragePose(db, GetStarterPortIndexForRegion(region), 18f, out _);

        public static bool TryFindSurveyedAnchoragePose(
            WorldDatabase db,
            int portIndex,
            float clearanceMeters,
            out Vector3 pose,
            out Quaternion defaultRot,
            Vector3? avoidPos = null,
            Guid excludeVesselId = default)
        {
            for (int i = 0; i < SurveyedAnchorages.Length; i++)
            {
                if (SurveyedAnchorages[i].PortIndex == portIndex)
                {
                    pose = ScanAnchorageGrid(db, SurveyedAnchorages[i], clearanceMeters, avoidPos, excludeVesselId);
                    defaultRot = SurveyedAnchorages[i].DefaultRot;
                    return true;
                }
            }
            pose = Vector3.zero;
            defaultRot = Quaternion.identity;
            return false;
        }

        public static Vector3 FindPortHarbourAnchoragePose(
            WorldDatabase db,
            int portIndex,
            float clearanceMeters,
            out Quaternion defaultRot,
            Vector3? avoidPos = null,
            Guid excludeVesselId = default)
        {
            if (TryFindSurveyedAnchoragePose(db, portIndex, clearanceMeters, out Vector3 pose, out defaultRot, avoidPos, excludeVesselId))
                return pose;

            // Fall back to starter harbour anchorage for the port's region only when explicitly requested
            // via region helper; otherwise caller should use local clearance near the port.
            int region = 0;
            if (WorldPortCatalog.TryGetPort(portIndex, out PortCatalogEntry port))
                region = port.Region;
            if (TryFindSurveyedAnchoragePose(db, GetStarterPortIndexForRegion(region), clearanceMeters, out pose, out defaultRot, avoidPos, excludeVesselId))
                return pose;

            defaultRot = Quaternion.identity;
            return Vector3.zero;
        }

        /// <summary>
        /// Plans a starter boat spawn (initial world, new player spawn, late claim, or idle-starter restore).
        /// Pier berth first (moored, anchor stowed) -> surveyed harbour anchorage (anchored, not moored).
        /// </summary>
        public static VesselSpawnPlan PlanStarterSpawn(WorldDatabase db, int region, int prefabIndex = 10)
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
                avoidShowcasePos: null);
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
            Quaternion requestedSpawnRot)
        {
            _ = regionHint;
            Vector3 clampedPos = new Vector3(
                requestedSpawnPos.x,
                Math.Max(-5f, Math.Min(25f, requestedSpawnPos.y)),
                requestedSpawnPos.z);
            Quaternion safeRot = NormalizeOrIdentity(requestedSpawnRot);

            int portIndex = -1;
            if (WorldPortCatalog.FindNearestPort(clampedPos, out PortCatalogEntry nearestPort, out float distMeters) &&
                distMeters <= SurveyedPortMatchRadiusMeters)
            {
                portIndex = nearestPort.PortIndex;
            }

            // Only share Berth 0 with a starter prefab (#10/#40/#90) when that vanilla scene hull is already
            // tracked/owned in the world database (so it is not sitting unowned with a FOR SALE sign).
            // Unowned showcase hulls (including starter hulls at non-start regions and #20/#30/#50/#70/#80/#252)
            // remain visible at their FOR SALE berth, so never spawn a purchased clone on top of them.
            bool ownedVanillaStarter = IsStarterHullPrefab(prefabIndex) &&
                db != null && prefabIndex > 0 && prefabIndex <= ushort.MaxValue &&
                db.VesselByBoatIndex.ContainsKey((ushort)prefabIndex);
            Vector3? avoidShowcase = ownedVanillaStarter ? (Vector3?)null : clampedPos;
            bool surveyed = portIndex >= 0 && HasSurveyedPort(portIndex);

            return PlanAtPort(
                db,
                portIndex,
                prefabIndex,
                clampedPos,
                safeRot,
                allowPierBerth: surveyed,
                avoidShowcasePos: avoidShowcase);
        }

        /// <summary>
        /// Plans an anchored harbour recovery or admin restore at a specific port.
        /// Uses surveyed harbour anchorage whenever the port has one.
        /// </summary>
        public static VesselSpawnPlan PlanRecoveryAnchorage(
            WorldDatabase db,
            PortCatalogEntry port,
            int prefabIndex,
            float fallbackY,
            Quaternion rot,
            Guid excludeVesselId = default)
        {
            float clearance = GetHullAnchorageClearance(prefabIndex);
            Quaternion safeRot = NormalizeOrIdentity(rot);
            if (TryFindSurveyedAnchoragePose(db, port.PortIndex, clearance, out Vector3 anchoragePos, out Quaternion defaultRot, excludeVesselId: excludeVesselId))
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

            Vector3 fallbackPos = FindClearBerthNear(db, new Vector3(port.X, fallbackY, port.Z), clearance, excludeVesselId: excludeVesselId);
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
            Guid excludeVesselId = default)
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
                    if (IsAnchoragePoseClear(db, candidate, minClearance, avoidPos, excludeVesselId))
                        return candidate;
                }
            }
            return new Vector3(anchorPos.x + Math.Max(26f, minClearance + 8f), anchorPos.y, anchorPos.z + Math.Max(26f, minClearance + 8f));
        }

        private static VesselSpawnPlan PlanAtPort(
            WorldDatabase db,
            int portIndex,
            int prefabIndex,
            Vector3 fallbackPos,
            Quaternion fallbackRot,
            bool allowPierBerth,
            Vector3? avoidShowcasePos)
        {
            float clearance = GetHullAnchorageClearance(prefabIndex);

            // 1. Surveyed pier berth first (same for starter and purchased vessels).
            if (allowPierBerth && portIndex >= 0 &&
                TryFindFreePierBerth(db, portIndex, out WorldDatabase.StarterPierBerth pierBerth,
                    avoidShowcasePos, avoidShowcasePos.HasValue ? Math.Max(PierBerthOccupancyRadius, 7.5f) : 0f))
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
                TryFindSurveyedAnchoragePose(db, portIndex, clearance, out Vector3 anchoragePos, out Quaternion defaultRot, avoidShowcasePos))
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
            Vector3 finalPos = FindClearBerthNear(db, fallbackPos, clearance, avoidShowcasePos);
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
            Vector3? avoidPos,
            Guid excludeVesselId = default)
        {
            for (int row = 0; row <= 24; row++)
            {
                for (int c = 0; c < spec.ColOffsets.Length; c++)
                {
                    Vector3 candidate = spec.Origin + spec.Waterward * (spec.BaseDist + spec.RowStep * row) + spec.Lateral * spec.ColOffsets[c];
                    candidate.y = spec.WaterlineY;
                    if (IsAnchoragePoseClear(db, candidate, clearanceMeters, avoidPos, excludeVesselId))
                        return candidate;
                }
            }
            Vector3 fallback = spec.Origin + spec.Waterward * Math.Max(36f, spec.BaseDist + spec.RowStep);
            fallback.y = spec.WaterlineY;
            return fallback;
        }

        private static bool IsAnchoragePoseClear(
            WorldDatabase db,
            Vector3 candidate,
            float clearanceMeters,
            Vector3? avoidPos,
            Guid excludeVesselId)
        {
            float clearanceSq = clearanceMeters * clearanceMeters;
            if (avoidPos.HasValue && HorizontalDistSq(candidate, avoidPos.Value) < clearanceSq)
                return false;
            if (db == null) return true;
            foreach (var v in db.Vessels.Values)
            {
                if (v == null || v.IsStored || (excludeVesselId != Guid.Empty && v.VesselId == excludeVesselId))
                    continue;
                float required = Math.Max(clearanceMeters, GetHullAnchorageClearance(v.PrefabIndex));
                if (HorizontalDistSq(v.RealPos, candidate) < required * required)
                    return false;
            }
            return true;
        }

        private static bool IsPoseOccupied(WorldDatabase db, Vector3 candidate, float clearanceSq)
        {
            if (db == null) return false;
            foreach (var v in db.Vessels.Values)
            {
                if (v == null || v.IsStored) continue;
                if (HorizontalDistSq(v.RealPos, candidate) < clearanceSq)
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
