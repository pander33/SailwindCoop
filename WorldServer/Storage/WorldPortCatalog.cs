using System;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    public readonly struct PortCatalogEntry
    {
        public readonly int PortIndex;
        public readonly string Name;
        public readonly int Region;
        public readonly bool IsShipyardHub;
        public readonly float X;
        public readonly float Z;

        public PortCatalogEntry(int portIndex, string name, int region, bool isShipyardHub, float x, float z)
        {
            PortIndex = portIndex;
            Name = name;
            Region = region;
            IsShipyardHub = isShipyardHub;
            X = x;
            Z = z;
        }
    }

    /// <summary>
    /// Canonical vanilla Sailwind port coordinates, hull catalog, and gold pricing shared between
    /// WorldServer and Unity client without UnityEngine scene dependencies.
    /// </summary>
    public static class WorldPortCatalog
    {
        public const float SellProximityMeters = 450f;

        public static readonly PortCatalogEntry[] Ports =
        {
            new PortCatalogEntry(0, "Gold Rock City", 0, true, -43634.7f, -44085.9f),
            new PortCatalogEntry(1, "Al'Nilem", 0, false, -49032.2f, -42919.4f),
            new PortCatalogEntry(2, "Neverdin", 0, false, -48883.1f, -45969.9f),
            new PortCatalogEntry(3, "Albacore Town", 0, false, -40468.1f, -46660.4f),
            new PortCatalogEntry(4, "Alchemist's Island", 0, false, -43817.9f, -47970.2f),
            new PortCatalogEntry(5, "Al'Ankh Academy", 0, false, -48307.4f, -40307.2f),
            new PortCatalogEntry(6, "Oasis", 0, false, -45691.7f, -29284.2f),
            new PortCatalogEntry(9, "Dragon Cliffs", 1, true, 42947.3f, -41899.4f),
            new PortCatalogEntry(10, "Sanctuary", 1, false, 46179.8f, -37093.3f),
            new PortCatalogEntry(11, "Crab Beach", 1, false, 43987.3f, -38791.5f),
            new PortCatalogEntry(12, "New Port", 1, false, 42656.5f, -35039.8f),
            new PortCatalogEntry(13, "Sage Hills", 1, false, 40588.2f, -45954.8f),
            new PortCatalogEntry(14, "Serpent Isle", 1, false, 39615.5f, -37908.5f),
            new PortCatalogEntry(15, "Fort Aestrin", 2, true, 5720.0f, 39008.4f),
            new PortCatalogEntry(16, "Sunspire", 2, false, 8444.3f, 37855.7f),
            new PortCatalogEntry(17, "Mount Malefic", 2, false, 10468.8f, 35422.0f),
            new PortCatalogEntry(18, "Siren Song", 2, false, 5187.5f, 42780.7f),
            new PortCatalogEntry(19, "Eastwind", 2, false, 1948.7f, 44146.4f),
            new PortCatalogEntry(20, "Happy Bay", 2, true, 32233.4f, -5727.2f),
            new PortCatalogEntry(21, "Chronos", 2, false, 201823.3f, 21549.6f),
            new PortCatalogEntry(22, "Kicia Bay", 3, false, 26042.2f, -70993.3f),
            new PortCatalogEntry(23, "Fire Fish Town", 3, false, 28401.3f, -70686.5f),
            new PortCatalogEntry(24, "On'na", 3, false, 25442.4f, -69426.7f),
            new PortCatalogEntry(25, "Sen'na", 3, false, 24594.2f, -69832.5f),
            new PortCatalogEntry(26, "Aestra Abbey", 2, false, 3119.7f, 39209.1f),
            new PortCatalogEntry(27, "Fey Valley", 2, false, 6588.7f, 42401.5f),
            new PortCatalogEntry(28, "Firefly Grotto", 2, false, 7159.6f, 40847.0f),
            new PortCatalogEntry(29, "Turtle Island", 1, false, 47305.8f, -41074.8f),
            new PortCatalogEntry(30, "Dead Cove", 1, false, 38568.3f, -40140.3f),
            new PortCatalogEntry(31, "Old Ankh Town", 0, false, -45172.2f, -47318.2f),
            new PortCatalogEntry(32, "Mirage Mountain", 0, false, -40507.0f, -26403.5f),
            new PortCatalogEntry(33, "Saffron Island", 0, false, -37751.7f, -17208.1f),
        };

        public static bool IsHouseSceneIndex(ushort sceneIndex)
            => VesselCatalogService.Default.IsHouseSceneIndex(sceneIndex);

        public static bool IsPurchasableShipSceneIndex(ushort sceneIndex)
            => VesselCatalogService.Default.IsPurchasableShipSceneIndex(sceneIndex);

        public static string DescribeHull(int sceneIndex)
            => VesselCatalogService.Default.DescribeHull(sceneIndex);

        public static int GetShipGoldPrice(int sceneIndex, int expectedFallback = 2500)
            => VesselCatalogService.Default.GetShipGoldPrice(sceneIndex, expectedFallback);

        public static int GetSellRefundGold(int prefabIndex, int recordedPurchasePriceGold)
            => VesselCatalogService.Default.GetSellRefundGold(prefabIndex, recordedPurchasePriceGold);

        public static bool FindNearestPort(Vector3 realPos, out PortCatalogEntry nearest, out float distanceMeters)
        {
            nearest = default;
            distanceMeters = float.MaxValue;
            float bestSq = float.MaxValue;
            int bestIdx = -1;
            for (int i = 0; i < Ports.Length; i++)
            {
                float dx = realPos.x - Ports[i].X;
                float dz = realPos.z - Ports[i].Z;
                float sq = dx * dx + dz * dz;
                if (sq < bestSq)
                {
                    bestSq = sq;
                    bestIdx = i;
                }
            }
            if (bestIdx < 0) return false;
            nearest = Ports[bestIdx];
            distanceMeters = (float)Math.Sqrt(bestSq);
            return true;
        }

        public static bool TryGetPort(int portIndex, out PortCatalogEntry port)
        {
            for (int i = 0; i < Ports.Length; i++)
            {
                if (Ports[i].PortIndex == portIndex)
                {
                    port = Ports[i];
                    return true;
                }
            }
            port = default;
            return false;
        }

        public static string FormatLocationHint(Vector3 realPos)
        {
            if (!FindNearestPort(realPos, out PortCatalogEntry port, out float distMeters))
                return "at sea";
            if (distMeters <= 500f)
                return "at " + port.Name;

            double km = Math.Round(distMeters / 1000.0, 1);
            float dx = realPos.x - port.X;
            float dz = realPos.z - port.Z;
            string compass = FormatCompass(dx, dz);
            return km.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " km " + compass + " of " + port.Name;
        }

        private static string FormatCompass(float dx, float dz)
        {
            double angle = Math.Atan2(dx, dz) * (180.0 / Math.PI);
            if (angle < 0) angle += 360.0;
            int sector = ((int)Math.Round(angle / 45.0)) & 7;
            switch (sector)
            {
                case 0: return "N";
                case 1: return "NE";
                case 2: return "E";
                case 3: return "SE";
                case 4: return "S";
                case 5: return "SW";
                case 6: return "W";
                default: return "NW";
            }
        }

        // Exact SaveableObject (body) -> BoatEmbarkCollider parent (hull) local transforms for all
        // vanilla playable boat prefabs and the supported ship mods. Every vanilla Sailwind hull child is rotated 270 deg around Y
        // relative to its SaveableObject body and offset vertically (plus Z=-1 on junk small #90).
        private static readonly Quaternion VanillaHullRotInBody =
            new Quaternion(0f, -0.70710678f, 0f, 0.70710678f);

        public static bool TryGetVesselHullInBody(int prefabIndex, out Vector3 hullOffsetInBody, out Quaternion hullRotInBody)
        {
            hullRotInBody = VanillaHullRotInBody;
            switch (prefabIndex)
            {
                case 10: // BOAT dhow small (10)
                    hullOffsetInBody = new Vector3(0f, 1.55f, 0f);
                    return true;
                case 20: // BOAT dhow medium (20)
                    hullOffsetInBody = new Vector3(0f, 0.80f, 0f);
                    return true;
                case 30: // BOAT dhow large (30)
                    hullOffsetInBody = new Vector3(0f, 0.70f, 0f);
                    return true;
                case 40: // BOAT medi small (40)
                    hullOffsetInBody = new Vector3(0f, 1.00f, 0f);
                    return true;
                case 50: // BOAT medi medium (50)
                    hullOffsetInBody = new Vector3(0f, 0.25f, 0f);
                    return true;
                case 70: // BOAT junk large (70)
                    hullOffsetInBody = new Vector3(0f, 0.00f, 0f);
                    return true;
                case 80: // BOAT junk medium (80)
                    hullOffsetInBody = new Vector3(0f, 1.00f, 0f);
                    return true;
                case 90: // BOAT junk small singleroof(90)
                    hullOffsetInBody = new Vector3(0f, 1.55f, -1.00f);
                    return true;
                // Shattered Seas hulls keep the stock hull rotation.
                case 153: // BOAT Shroud Large (Veil Piercer)
                    hullOffsetInBody = new Vector3(0f, 2.97f, 0f);
                    return true;
                case 160: // BOAT Shroud Small (160) (Sh'ba)
                    hullOffsetInBody = Vector3.zero;
                    return true;
                case 163: // BOAT Shroud Small (163) (Sloop)
                    hullOffsetInBody = new Vector3(0f, 0.20f, -1.11f);
                    return true;
                default:
                    hullOffsetInBody = Vector3.zero;
                    hullRotInBody = Quaternion.identity;
                    return false;
            }
        }

        // Conservative central drop zones, pending live deck surveys. The hull's
        // +X maps to body +Z (fore/aft), and hull Z spans the beam.
        public static bool TryGetVanillaDeckBounds(int prefabIndex, out float halfWidthX,
            out float minZ, out float maxZ, out float deckY)
        {
            deckY = 0.5f;
            float beam;
            switch (prefabIndex)
            {
                case 10: case 40: case 90: halfWidthX = 1.5f; beam = .75f; break;
                case 20: case 50: case 80: halfWidthX = 2.25f; beam = 1.5f; break;
                case 30: case 70: halfWidthX = 3f; beam = 1.5f; break;
                default: halfWidthX = minZ = maxZ = deckY = 0; return false;
            }
            minZ = -beam;
            maxZ = beam;
            return true;
        }

        public static bool TryGetVanillaDeckStandPose(int prefabIndex, out Vector3 hullLocalPos)
        {
            // Same hull-local player anchor as crew reassignment. Never add the body offset here.
            bool known = TryGetVanillaDeckBounds(prefabIndex, out _, out _, out _, out _);
            hullLocalPos = known ? new Vector3(0, 1.8f, 0) : Vector3.zero;
            return known;
        }

        public static Quaternion NormalizeOrIdentity(Quaternion q)
        {
            float sqr = q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w;
            if (sqr < 1e-6f || float.IsNaN(sqr) || float.IsInfinity(sqr))
                return Quaternion.identity;
            float inv = 1f / (float)Math.Sqrt(sqr);
            return new Quaternion(q.x * inv, q.y * inv, q.z * inv, q.w * inv);
        }

        // Pure managed inverse (avoids UnityEngine.Quaternion.Inverse ECall in headless/.NET Framework harnesses).
        public static Quaternion InverseOrIdentity(Quaternion q)
        {
            float sqr = q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w;
            if (sqr < 1e-6f || float.IsNaN(sqr) || float.IsInfinity(sqr))
                return Quaternion.identity;
            float inv = 1f / sqr;
            return new Quaternion(-q.x * inv, -q.y * inv, -q.z * inv, q.w * inv);
        }

        public static bool ConvertHullLocalToBodyLocal(
            int prefabIndex,
            Vector3 hullLocalPos,
            Quaternion hullLocalRot,
            out Vector3 bodyLocalPos,
            out Quaternion bodyLocalRot)
        {
            Quaternion safeRot = NormalizeOrIdentity(hullLocalRot);
            if (!TryGetVesselHullInBody(prefabIndex, out Vector3 hullOffset, out Quaternion hullRot))
            {
                bodyLocalPos = hullLocalPos;
                bodyLocalRot = safeRot;
                return false;
            }

            bodyLocalPos = hullOffset + (hullRot * hullLocalPos);
            bodyLocalRot = NormalizeOrIdentity(hullRot * safeRot);
            return true;
        }

        public static bool ConvertBodyLocalToHullLocal(
            int prefabIndex,
            Vector3 bodyLocalPos,
            Quaternion bodyLocalRot,
            out Vector3 hullLocalPos,
            out Quaternion hullLocalRot)
        {
            Quaternion safeRot = NormalizeOrIdentity(bodyLocalRot);
            if (!TryGetVesselHullInBody(prefabIndex, out Vector3 hullOffset, out Quaternion hullRot))
            {
                hullLocalPos = bodyLocalPos;
                hullLocalRot = safeRot;
                return false;
            }

            Quaternion invHullRot = InverseOrIdentity(hullRot);
            hullLocalPos = invHullRot * (bodyLocalPos - hullOffset);
            hullLocalRot = NormalizeOrIdentity(invHullRot * safeRot);
            return true;
        }

        /// <summary>
        /// Converts a vessel hull-local pose (e.g. PlayerStateMsg / PlayerRecord.SupportPos/Rot with Frame=Boat)
        /// into origin-stable world coordinates using the vessel's SaveableObject body world pose.
        /// Returns true when prefabIndex is a known vanilla hull; otherwise uses an identity hull-in-body
        /// approximation (never assumes dhow geometry) and returns false.
        /// </summary>
        public static bool ConvertHullLocalToWorldPose(
            int prefabIndex,
            Vector3 vesselBodyRealPos,
            Quaternion vesselBodyRot,
            Vector3 hullLocalPos,
            Quaternion hullLocalRot,
            out Vector3 worldPos,
            out Quaternion worldRot)
        {
            bool knownHull = ConvertHullLocalToBodyLocal(
                prefabIndex, hullLocalPos, hullLocalRot,
                out Vector3 bodyLocalPos, out Quaternion bodyLocalRot);
            Quaternion safeBodyRot = NormalizeOrIdentity(vesselBodyRot);
            worldPos = vesselBodyRealPos + (safeBodyRot * bodyLocalPos);
            worldRot = NormalizeOrIdentity(safeBodyRot * bodyLocalRot);
            return knownHull;
        }

        /// <summary>
        /// Converts a vessel body-local position (e.g. free VesselDeck ItemRecord.LocalPos)
        /// into origin-stable world coordinates without applying any hull-to-body offset.
        /// </summary>
        public static Vector3 ConvertBodyLocalToWorldPos(
            Vector3 vesselBodyRealPos,
            Quaternion vesselBodyRot,
            Vector3 bodyLocalPos)
        {
            Quaternion safeBodyRot = NormalizeOrIdentity(vesselBodyRot);
            return vesselBodyRealPos + (safeBodyRot * bodyLocalPos);
        }
    }
}
