using System;
using System.Collections.Generic;
using System.IO;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    // Frozen proof inputs, not a simulator of EO credit, FX, or reputation.
    // The operator owns the captured level band and its observed credit terms.
    internal sealed class CargoCreditSchedule
    {
        internal readonly Dictionary<int, Terms> Ports = new Dictionary<int, Terms>();
        internal bool Native { get; private set; }

        // Standard regional-account boundaries read from the pinned Sailwind
        // 1.0.2 game assembly; EO 1.2.4 delegates to these outside Chronos.
        // EO credit capacity is finite through level 8; infinite lines are
        // intentionally excluded from this bounded private-wallet provider.
        private static readonly int[] NativeThresholds =
            { 0, 300, 1200, 3600, 9000, 18000, 36000, 72000, 144000, 288000, 576000 };
        private static readonly double[] NativeCapacity =
            { 0, 10000, 20000, 40000, 60000, 80000, 100000, 200000, 400000 };
        private static readonly double[] NativeInterest =
            { 0.7, 0.7, 0.6, 0.5, 0.4, 0.3, 0.25, 0.2, 0.15 };

        internal sealed class Terms
        {
            public int MinPoints, MaxPoints;
            public double CreditUnits, Interest;
        }

        internal static CargoCreditSchedule Read(CargoTradeCatalog catalog, object input)
        {
            bool native = catalog.PriceGrid?.NativeQuotes == true;
            if (catalog.PriceGrid?.RequiresVerifiedCondition != true || !(input is Dictionary<string, object> descriptor) ||
                SimpleJson.GetInt(descriptor, "Format", -1) != (native ? 2 : 1))
                throw new InvalidDataException("Cargo credit requires the verified fixed-grid Format 1 or native EO reference Format 2 terms.");
            var rows = SimpleJson.GetObjectList(descriptor, "Ports");
            if (rows.Count != 1)
                throw new InvalidDataException("The cargo credit pilot supports one lending port.");
            var result = new CargoCreditSchedule { Native = native };
            foreach (var row in rows)
            {
                int id = SimpleJson.GetInt(row, "PortId", -1);
                int min = SimpleJson.GetInt(row, "MinimumReputation", -1);
                int max = SimpleJson.GetInt(row, "MaximumReputation", -1);
                if (!catalog.Ports.TryGetValue(id, out var port) || port.Currency > 2 || min <= 0 ||
                    max < min || max > 100000000)
                    throw new InvalidDataException("Invalid cargo credit port or verified reputation band.");
                var terms = new Terms { MinPoints = min, MaxPoints = max,
                    CreditUnits = Number(row, "CreditUnits", 1, 100000000),
                    Interest = Number(row, "Interest", 0.0001, 1) };
                // Catalog credit rates use the same validated fixed currency
                // observation as their port. Never quote from a missing rate.
                if (catalog.Rates == null || catalog.Rates.Length != 4 ||
                    double.IsNaN(catalog.Rates[port.Currency]) || catalog.Rates[port.Currency] <= 0)
                    throw new InvalidDataException("Cargo credit port has no pinned FX rate.");
                if (native)
                {
                    int level = SimpleJson.GetInt(row, "Level", -1);
                    int lender = SimpleJson.GetInt(row, "LenderAccount", -1);
                    int currency = SimpleJson.GetInt(row, "LenderCurrency", -1);
                    if (level < 1 || level >= NativeCapacity.Length || port.ReferenceReputation != level ||
                        !WorldPortCatalog.TryGetPort(id, out var island) || lender != island.Region ||
                        lender != port.Currency || currency != lender ||
                        terms.MinPoints != NativeThresholds[level] || terms.MaxPoints != NativeThresholds[level + 1] - 1 ||
                        terms.CreditUnits != NativeCapacity[level] || terms.Interest != NativeInterest[level] ||
                        SimpleJson.GetInt(row, "FxDay", -1) != catalog.PriceGrid.FxDay ||
                        Number(row, "SmoothRate", 0.00001, 10000) != catalog.Rates[currency])
                        throw new InvalidDataException("Native cargo credit requires coherent EO 1.2.4 regional loan terms, reputation and double FX evidence.");
                }
                result.Ports.Add(id, terms);
            }
            return result;
        }

        private static double Number(Dictionary<string, object> row, string key, double min, double max)
        {
            if (row.TryGetValue(key, out var raw))
            {
                double d = raw is double number ? number : raw is long integer ? integer : double.NaN;
                if (d >= min && d <= max) return d;
            }
            throw new InvalidDataException("Invalid verified cargo credit term: " + key);
        }

        internal bool Supports(HelloExtMsg hello)
        {
            ModFeatures required = ModFeatures.AtomicCargoCredit124;
            if (Native) required |= ModFeatures.EconomyNativeCredit124;
            foreach (var cap in hello?.Capabilities ?? Array.Empty<ModCapabilityEntry>())
                if (cap != null && string.Equals(cap.Guid, CargoPriceGridProvider.EconomyOverhaulGuid, StringComparison.OrdinalIgnoreCase) &&
                    cap.Version == CargoPriceGridProvider.EconomyOverhaulVersion &&
                    (cap.FeatureFlags & (ulong)required) == (ulong)required)
                    return true;
            return false;
        }
    }
}
