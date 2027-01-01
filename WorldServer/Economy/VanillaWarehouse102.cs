using UnityEngine;

namespace SailwindCoop.WorldServer
{
    // Immutable verification facts only. No starting supply or exchange rates.
    // Keep the original survey identity and data for every world. Steam 27456040
    // warehouse facts match at game float precision; admission is feature-scoped
    // and does not replace this survey or choose a new catalog on peer join.
    internal static class VanillaWarehouse102
    {
        // Native GenerateMailMission creates this surveyed prefab independently
        // of IslandMissionOffice.goodsInWarehouse; Good index 51 is not a warehouse listing.
        internal const int NativeMailPrefab = 221;

        // All payable native goods have the same default scalar state at each port.
        // Keep this lookup independent of warehouse activation, overrides and prices.
        // The extra zero-value native Good (mail, #221) is not a warehouse listing.
        internal static bool TryFreightScalars(int prefab, out float amount, out float health)
        {
            amount = health = 0f;
            if (prefab == NativeMailPrefab) return true;
            if (!FreightDefaults.Native.TryGoodForPrefab(prefab, out var item)) return false;
            amount = item.Amount;
            health = item.Health;
            return true;
        }

        internal static bool TryFreightGoodIndex(int prefab, out int good)
        {
            // The surveyed native mail placeholder is not a payable warehouse row.
            if (prefab == NativeMailPrefab) { good = 51; return true; }
            if (FreightDefaults.Native.TryGoodForPrefab(prefab, out var item)) { good = item.Id; return true; }
            good = 0;
            return false;
        }

        private static class FreightDefaults
        {
            internal static readonly CargoTradeCatalog.Port Native = new CargoTradeCatalog.Port();
            static FreightDefaults() => PopulateGoods(Native, 0, 0f);
        }

        private static void PopulateGoods(CargoTradeCatalog.Port row, int port, float threshold)
        {
            void Offer(int id, int prefab, float value, float variation, int origin,
                float amount, float health, float minAmount, float minHealth)
            {
                var item = new CargoTradeCatalog.Good
                {
                    Id = id, Prefab = prefab, BasePrice = value, Variation = variation,
                    CanBuy = origin < 0 || origin == port, PurchaseLimit = threshold,
                    Amount = amount, Health = health, MinAmount = minAmount, MinHealth = minHealth
                };
                row.Goods.Add(id, item);
                row.ByPrefab.Add(prefab, item);
            }
            Offer(1, 1, 472f, 1f, -1, 12f, 0f, 12f, 0f);
            Offer(2, 2, 232f, 1f, -1, 16f, 0f, 16f, 0f);
            Offer(3, 3, 808f, 1f, -1, 12f, 0f, 12f, 0f);
            Offer(4, 4, 680f, 1f, -1, 8f, 0f, 8f, 0f);
            Offer(5, 5, 1500f, 1f, -1, 0f, 0f, 0f, 0f);
            Offer(6, 6, 424f, 1f, -1, 16f, 0f, 16f, 0f);
            Offer(7, 7, 540f, 1f, -1, 10f, 0f, 10f, 0f);
            Offer(8, 8, 472f, 1f, -1, 12f, 0f, 12f, 0f);
            Offer(9, 9, 360f, 1f, -1, 16f, 0f, 16f, 0f);
            Offer(10, 10, 120f, 1f, -1, 1f, 60f, 0f, 60f);
            Offer(11, 11, 220f, 1f, -1, 2f, 60f, 0f, 60f);
            Offer(12, 12, 200f, 1f, -1, 6f, 60f, 0f, 60f);
            Offer(13, 13, 300f, 1f, -1, 3f, 60f, 0f, 60f);
            Offer(14, 14, 520f, 1f, -1, 16f, 0f, 16f, 0f);
            Offer(15, 15, 616f, 1f, -1, 16f, 0f, 16f, 0f);
            Offer(16, 16, 904f, 1f, -1, 12f, 0f, 12f, 0f);
            Offer(17, 17, 520f, 1f, -1, 30f, 0f, 30f, 0f);
            Offer(18, 18, 392f, 1f, -1, 16f, 0f, 16f, 0f);
            Offer(19, 19, 670f, 1f, -1, 9f, 0f, 9f, 0f);
            Offer(20, 20, 30000f, 3f, -1, 0f, 0f, 0f, 0f);
            Offer(21, 21, 5500f, 0.800000012f, -1, 0f, 0f, 0f, 0f);
            Offer(22, 22, 80000f, 1.79999995f, -1, 0f, 0f, 0f, 0f);
            Offer(23, 23, 3000f, 0.800000012f, -1, 0f, 0f, 0f, 0f);
            Offer(24, 24, 1000f, 1f, -1, 0f, 0f, 0f, 0f);
            Offer(25, 25, 900f, 1f, -1, 0f, 0f, 0f, 0f);
            Offer(26, 26, 2000f, 1f, -1, 0f, 0f, 0f, 0f);
            Offer(27, 27, 600f, 1f, -1, 0f, 0f, 0f, 0f);
            Offer(28, 28, 3300f, 1f, -1, 0f, 0f, 0f, 0f);
            Offer(29, 29, 1200f, 1f, -1, 0f, 0f, 0f, 0f);
            Offer(30, 30, 1600f, 1f, -1, 0f, 0f, 0f, 0f);
            Offer(31, 201, 1600f, 1.25f, 21, 16f, 0f, 0f, 0f);
            Offer(32, 202, 12000f, 1.5f, 21, 0f, 0f, 0f, 0f);
            Offer(33, 203, 2400f, 1f, -1, 0f, 0f, 0f, 0f);
            Offer(34, 204, 6600f, 1f, -1, 0f, 0f, 0f, 0f);
            Offer(35, 205, 9000f, 2.25f, -1, 0f, 0f, 0f, 0f);
            Offer(36, 206, 400f, 1f, -1, 5f, 60f, 0f, 60f);
            Offer(37, 207, 1150f, 1f, -1, 6f, 0f, 6f, 0f);
            Offer(38, 208, 3080f, 1f, -1, 6f, 0f, 6f, 0f);
            Offer(39, 209, 1350f, 1f, -1, 6f, 0f, 6f, 0f);
            Offer(40, 210, 960f, 1f, -1, 6f, 0f, 6f, 0f);
            Offer(41, 211, 3850f, 1.39999998f, 25, 6f, 0f, 6f, 0f);
            Offer(42, 212, 750f, 1f, -1, 0f, 0f, 0f, 0f);
            Offer(43, 213, 1720f, 1.25f, -1, 24f, 0f, 24f, 0f);
            Offer(44, 214, 904f, 1.25f, -1, 24f, 0f, 24f, 0f);
            Offer(46, 216, 1120f, 1f, -1, 60f, 0f, 60f, 0f);
            Offer(47, 217, 6000f, 1.85000002f, -1, 0f, 0f, 0f, 0f);
            Offer(48, 218, 3500f, 1f, -1, 0f, 0f, 0f, 0f);
            Offer(49, 219, 2200f, 1f, -1, 0f, 0f, 0f, 0f);
            Offer(50, 220, 2600f, 1.25f, 22, 0f, 0f, 0f, 0f);
            Offer(52, 222, 1300f, 1f, -1, 0f, 0f, 0f, 0f);
            Offer(53, 223, 2400f, 1f, -1, 0f, 0f, 0f, 0f);
            Offer(54, 224, 160f, 1f, -1, 12f, 0f, 12f, 0f);
            Offer(55, 225, 6600f, 0.800000012f, -1, 0f, 0f, 0f, 0f);
            Offer(56, 226, 12000f, 1f, -1, 0f, 0f, 0f, 0f);
            Offer(57, 227, 4000f, 1f, -1, 0f, 0f, 0f, 0f);
            Offer(58, 228, 400f, 1f, -1, 8f, 60f, 0f, 60f);
            Offer(59, 229, 900f, 1f, -1, 0f, 0f, 0f, 0f);
            Offer(60, 230, 4000f, 1f, -1, 0f, 0f, 0f, 0f);
            Offer(61, 231, 1500f, 1f, -1, 0f, 0f, 0f, 0f);
            Offer(62, 232, 800f, 1f, -1, 0f, 0f, 0f, 0f);
            Offer(63, 233, 6000f, 1.5f, -1, 400f, 0f, 400f, 0f);
            Offer(64, 234, 8000f, 1f, 33, 0f, 0f, 0f, 0f);
        }

        internal static CargoTradeCatalog Create()
        {
            var profile = new CargoTradeCatalog
            {
                Digest = "9f0784e982630bb18b6a971268057063d9a20cf83f7640719c39ae3eeffbda20",
                GameVersion = "1.0.2", GameBuild = "27229928", LiveWarehouse = true
            };

            void Add(int port, byte region, bool conversion, float threshold, Vector3 anchor,
                Quaternion rotation, Vector3 warehouse, Vector3 center, Vector3 size)
            {
                var row = new CargoTradeCatalog.Port
                {
                    Id = port, Currency = region, AllowsConversion = conversion,
                    // Native SpawnGood raises cargo along world Y, even at tilted markets.
                    // Keep the historical admission anchor and sale volume independent.
                    Spawn = warehouse + Vector3.up, Anchor = anchor, Rotation = WorldPortCatalog.NormalizeOrIdentity(rotation),
                    Warehouse = warehouse, TriggerCenter = center, TriggerHalfSize = size * 0.5f,
                    PriceCap = 100f, Positive = 0.38f, Negative = 1.68f
                };
                profile.Ports.Add(port, row);
                PopulateGoods(row, port, threshold);
            }

            Add(0, 0, true, -15f, new Vector3(-43634.7383f, 3.17000008f, -44085.918f),
                new Quaternion(0f, -0.513954759f, -0f, -0.857817292f), new Vector3(-43634.7383f, 2.17000008f, -44085.918f),
                new Vector3(-43633.6562f, 2.17000008f, -44085.1055f), new Vector3(19.4471512f, 15f, 17.2256184f));
            Add(1, 0, false, 1f, new Vector3(-49032.1758f, 5.33500004f, -42919.4336f),
                new Quaternion(0f, -0.543757677f, 0f, 0.83924228f), new Vector3(-49032.1758f, 4.33500004f, -42919.4336f),
                new Vector3(-49035.3477f, 4.33500004f, -42913.0352f), new Vector3(13.9764824f, 7.5f, 20.0204639f));
            Add(2, 0, false, 1f, new Vector3(-48883.1289f, 4.44999981f, -45969.875f),
                new Quaternion(0f, -0.260303646f, 0f, 0.965526819f), new Vector3(-48883.1289f, 3.45000005f, -45969.875f),
                new Vector3(-48886.1016f, 3.45000005f, -45970.0977f), new Vector3(12.1702538f, 7.5f, 21.3860455f));
            Add(3, 0, false, 1f, new Vector3(-40468.0508f, 4.10999966f, -46660.3867f),
                new Quaternion(0f, -0.992550611f, 0f, 0.121832937f), new Vector3(-40468.0508f, 3.1099999f, -46660.3867f),
                new Vector3(-40471.0195f, 3.1099999f, -46658.8281f), new Vector3(10.4659863f, 7.5f, 13.663475f));
            Add(4, 0, false, 1f, new Vector3(-43817.8555f, 6.9749999f, -47970.1914f),
                new Quaternion(0f, -0.53514713f, 0f, -0.844758868f), new Vector3(-43817.8555f, 5.9749999f, -47970.1914f),
                new Vector3(-43815.4102f, 5.9749999f, -47976f), new Vector3(17.0851612f, 15f, 21.7356606f));
            Add(5, 0, false, 1f, new Vector3(-48307.4414f, 2.625f, -40307.1914f),
                new Quaternion(0f, -0.901726604f, 0f, -0.432306737f), new Vector3(-48307.4414f, 1.625f, -40307.1914f),
                new Vector3(-48310.0156f, 1.625f, -40302.457f), new Vector3(18.7238197f, 7.5f, 27.5994911f));
            Add(6, 0, true, -5f, new Vector3(-45691.7148f, 2.90499997f, -29284.2051f),
                new Quaternion(0f, -0.281319827f, 0f, -0.959614038f), new Vector3(-45691.7148f, 1.90499997f, -29284.2051f),
                new Vector3(-45693.0195f, 1.90499997f, -29281.2988f), new Vector3(11.9442034f, 15f, 18.4851933f));
            Add(9, 1, true, -15f, new Vector3(42947.2656f, 2.60499954f, -41899.4297f),
                new Quaternion(-0.000124752201f, 0.287353694f, -0.000438371178f, 0.957824409f), new Vector3(42947.2656f, 1.60500002f, -41899.4297f),
                new Vector3(42951.75f, 1.60021806f, -41902.1562f), new Vector3(14.9812756f, 7.5f, 14.1212015f));
            Add(10, 1, false, 1f, new Vector3(46179.8086f, 4.44499969f, -37093.3398f),
                new Quaternion(0f, 0.527544379f, 0f, 0.849527478f), new Vector3(46179.8086f, 3.44499993f, -37093.3398f),
                new Vector3(46184.2148f, 3.44499993f, -37096.1133f), new Vector3(13.5929699f, 7.5f, 12.9382038f));
            Add(11, 1, false, 1f, new Vector3(43987.3281f, 4.72000027f, -38791.5352f),
                new Quaternion(0f, 0.394068182f, 0f, 0.919081211f), new Vector3(43987.3281f, 3.72000003f, -38791.5352f),
                new Vector3(43989.1758f, 3.72000003f, -38793.3633f), new Vector3(9.8132391f, 7.5f, 15.1162205f));
            Add(12, 1, true, -5f, new Vector3(42656.4766f, 2.34000015f, -35039.7461f),
                new Quaternion(0f, 0.124116503f, 0f, 0.992267668f), new Vector3(42656.4766f, 1.34000003f, -35039.7461f),
                new Vector3(42659.6914f, 1.34000003f, -35037.3438f), new Vector3(8.68020916f, 7.5f, 15.7525978f));
            Add(13, 1, false, 1f, new Vector3(40588.1641f, 2.83500004f, -45954.75f),
                new Quaternion(-0f, 0.989221632f, 0f, -0.146425933f), new Vector3(40588.1641f, 1.83500004f, -45954.75f),
                new Vector3(40586.875f, 1.83500004f, -45952.168f), new Vector3(12.9925871f, 15f, 15.7618923f));
            Add(14, 1, false, 1f, new Vector3(39614.9336f, 1.96999991f, -37909.293f),
                new Quaternion(-0.675350368f, 0.209528059f, 0.209527969f, 0.675350249f), new Vector3(39615.5f, 1.97000003f, -37908.4688f),
                new Vector3(39611.1719f, 1.96999919f, -37910.2773f), new Vector3(15.8760567f, 11.4905796f, 7.5f));
            Add(15, 2, true, -15f, new Vector3(5719.99121f, 3.70300007f, 39008.418f),
                new Quaternion(-0f, 0.520309567f, 0f, -0.85397774f), new Vector3(5719.99121f, 2.70300007f, 39008.418f),
                new Vector3(5719.9873f, 2.70300007f, 39007.8164f), new Vector3(16.0664978f, 15f, 21.6118317f));
            Add(16, 2, false, 1f, new Vector3(8444.30957f, 3.75999999f, 37855.6719f),
                new Quaternion(0f, -0.616044581f, 0f, 0.787711263f), new Vector3(8444.30957f, 2.75999999f, 37855.6719f),
                new Vector3(8438.61621f, 2.75999999f, 37853.4609f), new Vector3(34.6424179f, 15f, 22.4330826f));
            Add(17, 2, false, 1f, new Vector3(10468.75f, 2.79999995f, 35421.9609f),
                new Quaternion(0f, -0.0974788964f, 0f, 0.995237589f), new Vector3(10468.75f, 1.79999995f, 35421.9609f),
                new Vector3(10469.3652f, 1.79999995f, 35423.1094f), new Vector3(18.1976719f, 15f, 21.1398335f));
            Add(18, 2, false, 1f, new Vector3(5187.47021f, 2.66897774f, 42780.6523f),
                new Quaternion(0f, -0.797396421f, 0f, 0.603455842f), new Vector3(5187.47021f, 1.66897762f, 42780.6523f),
                new Vector3(5184.52051f, 1.66897762f, 42782.5977f), new Vector3(18.8545418f, 15f, 16.4898663f));
            Add(19, 2, false, 1f, new Vector3(1948.72998f, 2.6500001f, 44146.4297f),
                new Quaternion(0f, -0.755648196f, 0f, 0.654977679f), new Vector3(1948.72998f, 1.64999998f, 44146.4297f),
                new Vector3(1950.45178f, 1.64999998f, 44146.5078f), new Vector3(21.7313309f, 15f, 15.2061691f));
            Add(20, 2, true, -10f, new Vector3(32233.3809f, 4.91846466f, -5727.20996f),
                new Quaternion(0f, 0.310644507f, 0f, 0.950526178f), new Vector3(32233.3809f, 3.91846466f, -5727.20996f),
                new Vector3(32232.668f, 3.91846466f, -5732.54541f), new Vector3(16.7427959f, 15f, 24.6642208f));
            Add(21, 2, true, -5f, new Vector3(201823.344f, 7.86000013f, 21549.5703f),
                new Quaternion(0f, -0.436931103f, 0f, 0.899495006f), new Vector3(201823.344f, 6.86000013f, 21549.5703f),
                new Vector3(201810.891f, 6.86000013f, 21554.832f), new Vector3(25.3658257f, 15f, 37.0925598f));
            Add(22, 1, false, 1f, new Vector3(26042.1523f, 3.36999989f, -70993.3047f),
                new Quaternion(-3.52158906e-07f, -0.579605281f, 2.50446789e-07f, 0.814897358f), new Vector3(26042.1523f, 2.36999989f, -70993.3047f),
                new Vector3(26036.8262f, 2.70656705f, -70990.1719f), new Vector3(15.3160801f, 6.86245537f, 14.7028093f));
            Add(23, 1, false, 1f, new Vector3(28401.293f, 3.20136714f, -70686.4609f),
                new Quaternion(-4.2046787e-07f, -0.230842277f, 9.97307694e-08f, 0.972991168f), new Vector3(28401.293f, 2.20136714f, -70686.4531f),
                new Vector3(28395.2031f, 2.37378883f, -70680.4922f), new Vector3(16.2934589f, 6.53415918f, 20.1592751f));
            Add(24, 1, false, 1f, new Vector3(25442.3809f, 8.48999977f, -69426.6484f),
                new Quaternion(1.43815146e-08f, -0.999444127f, 4.31894165e-07f, -0.0333375223f), new Vector3(25442.3809f, 7.48999977f, -69426.6484f),
                new Vector3(25440.6172f, 8.40985489f, -69431.9688f), new Vector3(20.121088f, 5.69589806f, 17.3075294f));
            Add(25, 1, false, 1f, new Vector3(24594.2012f, 2.66999984f, -69832.5078f),
                new Quaternion(-3.8313226e-07f, -0.462576181f, 1.99872801e-07f, 0.886579514f), new Vector3(24594.2012f, 1.66999996f, -69832.5078f),
                new Vector3(24591.2793f, 2.5898416f, -69830.3594f), new Vector3(14.1997976f, 5.69589806f, 10.0461245f));
            Add(26, 2, false, 1f, new Vector3(3119.6499f, 4.11999989f, 39209.1016f),
                new Quaternion(0f, -0.406595439f, 0f, 0.913608313f), new Vector3(3119.6499f, 3.11999989f, 39209.1016f),
                new Vector3(3109.38989f, 3.11999989f, 39208.4805f), new Vector3(27.3828754f, 15f, 28.962513f));
            Add(27, 2, false, 1f, new Vector3(6588.66992f, 6.86000013f, 42401.4883f),
                new Quaternion(0f, -0.999628365f, 0f, 0.0272610094f), new Vector3(6588.66992f, 5.86000013f, 42401.4883f),
                new Vector3(6584.36133f, 5.86000013f, 42399.2969f), new Vector3(39.6580353f, 15f, 19.0706234f));
            Add(28, 2, false, 1f, new Vector3(7159.56006f, 3.30999994f, 40847f),
                new Quaternion(0f, -0.164381191f, 0f, -0.986396909f), new Vector3(7159.56006f, 2.30999994f, 40847f),
                new Vector3(7155.27832f, 4.20723486f, 40852.5312f), new Vector3(24.3669891f, 12.4703484f, 21.9132423f));
            Add(29, 1, false, 1f, new Vector3(47305.8164f, 8.39999962f, -41074.7539f),
                new Quaternion(0f, 0.98867923f, 0f, 0.150044441f), new Vector3(47305.8164f, 7.4000001f, -41074.7539f),
                new Vector3(47305.2422f, 8.07880592f, -41075.5742f), new Vector3(13.3832426f, 10.0334902f, 13.1543856f));
            Add(30, 1, false, 1f, new Vector3(38568.293f, 3.19899988f, -40140.2617f),
                new Quaternion(0f, 0.828751564f, 0f, -0.559616685f), new Vector3(38568.293f, 2.19899988f, -40140.2617f),
                new Vector3(38567.1953f, 2.87780571f, -40143.4727f), new Vector3(15.9016361f, 10.0334902f, 9.41279602f));
            Add(31, 0, false, 1f, new Vector3(-45172.1992f, 3.81899977f, -47318.168f),
                new Quaternion(0f, -0.194452792f, 0f, -0.980911851f), new Vector3(-45172.1992f, 2.81899977f, -47318.168f),
                new Vector3(-45173.7266f, 3.4978056f, -47315.1367f), new Vector3(15.9016361f, 10.0334902f, 9.41279602f));
            Add(32, 0, false, 1f, new Vector3(-40506.9609f, 7.36000061f, -26403.5098f),
                new Quaternion(-0f, 0.828751564f, 0f, -0.559616685f), new Vector3(-40506.9609f, 6.36000061f, -26403.5098f),
                new Vector3(-40508.0586f, 7.03880644f, -26406.7227f), new Vector3(15.9016361f, 10.0334902f, 9.41279602f));
            Add(33, 0, false, 1f, new Vector3(-37751.6914f, 5.43786478f, -17208.1191f),
                new Quaternion(0f, 0.589228153f, 0f, 0.807966709f), new Vector3(-37751.6914f, 4.43786478f, -17208.1191f),
                new Vector3(-37750.3633f, 5.11667061f, -17204.9961f), new Vector3(15.9016361f, 10.0334902f, 9.41279602f));
            return profile;
        }
    }
}
