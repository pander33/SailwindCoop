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

        public static bool IsHouseSceneIndex(ushort sceneIndex) => sceneIndex >= 201 && sceneIndex <= 206;

        public static bool IsPurchasableShipSceneIndex(ushort sceneIndex)
        {
            switch (sceneIndex)
            {
                case 10:
                case 20:
                case 30:
                case 40:
                case 50:
                case 70:
                case 80:
                case 90:
                case 252:
                    return true;
                default:
                    return false;
            }
        }

        public static string DescribeHull(int sceneIndex)
        {
            switch (sceneIndex)
            {
                case 10: return "Dhow";
                case 20: return "Sanbuq";
                case 30: return "Ganja";
                case 40: return "Cog";
                case 50: return "Brig";
                case 70: return "Jong";
                case 80: return "Junk";
                case 90: return "Kakham";
                case 252: return "Cutter";
                case 201:
                case 202:
                case 203:
                case 204:
                case 205:
                case 206:
                    return "House #" + sceneIndex;
                default:
                    return "Boat #" + sceneIndex;
            }
        }

        public static int GetShipGoldPrice(int sceneIndex, int expectedFallback = 2500)
        {
            switch (sceneIndex)
            {
                case 10: return 2500;
                case 20: return 16000;
                case 30: return 42000;
                case 40: return 2500;
                case 50: return 18000;
                case 70: return 45000;
                case 80: return 15000;
                case 90: return 2500;
                case 252: return 5000;
                default: return Math.Max(2500, expectedFallback);
            }
        }

        public static int GetSellRefundGold(int prefabIndex, int recordedPurchasePriceGold)
        {
            int full = recordedPurchasePriceGold > 0
                ? recordedPurchasePriceGold
                : GetShipGoldPrice(prefabIndex, 2500);
            return Math.Max(0, full / 2);
        }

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
    }
}
