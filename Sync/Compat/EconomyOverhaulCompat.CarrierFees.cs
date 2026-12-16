using System;
using System.IO;
using System.Security.Cryptography;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Sync
{
    internal static partial class EconomyOverhaulCompat
    {
        private static string _carrierGameAssemblyHash;

        internal static bool TryCarrierFeeIdentity(out string game, out string assembly, out string settings)
        {
            game = assembly = settings = "";
            try
            {
                if (_carrierGameAssemblyHash == null)
                {
                    using var sha = SHA256.Create();
                    using var stream = File.OpenRead(typeof(CargoCarrier).Assembly.Location);
                    _carrierGameAssemblyHash = IdentityCrypto.ToHex(sha.ComputeHash(stream));
                }
                if (!string.Equals(_carrierGameAssemblyHash, CargoPriceGridProvider.GameAssemblyDigest, StringComparison.Ordinal))
                    return false;
                game = _carrierGameAssemblyHash;
                if (!Present) return true;
                return TryEconomyOverhaulFingerprint(out assembly, out settings) &&
                    string.Equals(assembly, CargoPriceGridProvider.ReleasedEoDigest, StringComparison.Ordinal);
            }
            catch (Exception ex) { Fault("carrier fee fingerprint", ex); return false; }
        }
    }
}
