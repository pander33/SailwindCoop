using System;
using System.IO;
using System.Text;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        private CargoCarrierFeeCatalog _carrierFeeCatalog;
        internal bool CargoCarrierFeesActive => _carrierFeeCatalog != null;

        private void ValidateCargoCarrierFees()
        {
            Database.Sidecars.TryGetValue(CargoCarrierFeeCatalog.PinKey, out byte[] pinned);
            if (!Config.AuthoritativeCargoCarrierFees)
            {
                if (pinned != null) throw new InvalidDataException("Restore AuthoritativeCargoCarrierFees for this pinned world.");
                return;
            }

            var catalog = _carrierFeeCatalog ?? throw new InvalidDataException("Missing verified carrier fee profile.");
            if (pinned != null && !string.Equals(Encoding.ASCII.GetString(pinned), catalog.Digest, StringComparison.Ordinal))
                throw new InvalidDataException("Carrier fee profile differs from this world's pin. Restore the original profile.");
            if (pinned == null && !string.Equals(WorldBootstrapOrigin, "new-world", StringComparison.Ordinal))
                throw new InvalidDataException("Managed carrier fees require a fresh disposable world; legacy storage balances are not migrated.");
            _carrierFeeCatalog = catalog;
        }

        private void PrepareCargoCarrierFees()
        {
            if (_carrierFeeCatalog == null || Database.Sidecars.ContainsKey(CargoCarrierFeeCatalog.PinKey)) return;
            Database.Sidecars.Add(CargoCarrierFeeCatalog.PinKey, Encoding.ASCII.GetBytes(_carrierFeeCatalog.Digest));
            if (WriteAndPruneCheckpoint(adminBaseline: true) == null)
                throw new IOException("Unable to checkpoint managed carrier fee profile.");
            EmitLog("[Carrier] Activated pinned managed fees " + _carrierFeeCatalog.Digest + ".");
        }
    }
}
