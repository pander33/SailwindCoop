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

        internal sealed class Terms
        {
            public int MinPoints, MaxPoints;
            public double CreditUnits, Interest;
        }

        internal static CargoCreditSchedule Read(CargoTradeCatalog catalog, object input)
        {
            if (catalog.PriceGrid?.RequiresVerifiedCondition != true || !(input is Dictionary<string, object> descriptor) ||
                SimpleJson.GetInt(descriptor, "Format", -1) != 1)
                throw new InvalidDataException("Cargo credit requires a verified-condition EO fixed grid and Format 1 terms.");
            var rows = SimpleJson.GetObjectList(descriptor, "Ports");
            if (rows.Count != 1)
                throw new InvalidDataException("The cargo credit pilot supports one lending port.");
            var result = new CargoCreditSchedule();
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

        internal static bool Supports(HelloExtMsg hello)
        {
            foreach (var cap in hello?.Capabilities ?? Array.Empty<ModCapabilityEntry>())
                if (cap != null && string.Equals(cap.Guid, CargoPriceGridProvider.EconomyOverhaulGuid, StringComparison.OrdinalIgnoreCase) &&
                    cap.Version == CargoPriceGridProvider.EconomyOverhaulVersion &&
                    (cap.FeatureFlags & (ulong)ModFeatures.AtomicCargoCredit124) != 0)
                    return true;
            return false;
        }
    }
}
