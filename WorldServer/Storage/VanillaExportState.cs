using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    // Private to the world directory. This is not a join payload or a Mod API baseline.
    internal static class VanillaExportState
    {
        internal const string ModDataKey = "vanilla_moddata";
        internal const string FxImportKey = "vanilla_fx_imported";
        private const byte FxImportVersion = 1;
        private const int ModDataVersion = 1;
        private const int MaxEntries = 65536;
        private const int MaxBytes = 16 * 1024 * 1024; // Existing WST6 sidecar limit.
        private static readonly Encoding Utf8 = new UTF8Encoding(false, true);

        internal static void CaptureModData(WorldDatabase db, Dictionary<string, string> source)
        {
            if (source == null || source.Count == 0) return;
            if (source.Count > MaxEntries) throw new InvalidDataException("Too many imported mod data entries.");

            var keys = new List<string>(source.Keys);
            keys.Sort(StringComparer.Ordinal);
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream, Utf8, true))
            {
                writer.Write(ModDataVersion);
                writer.Write(keys.Count);
                foreach (string key in keys)
                {
                    WriteString(writer, key);
                    WriteString(writer, source[key]);
                }
                byte[] privateData = stream.ToArray();
                ClimateSaveBaseline.Seed(db, source);
                db.Sidecars[ModDataKey] = privateData;
            }
        }

        internal static Dictionary<string, string> ReadModData(WorldDatabase db)
        {
            if (!db.Sidecars.TryGetValue(ModDataKey, out byte[] bytes) ||
                bytes == null || bytes.Length < 8 || bytes.Length > MaxBytes)
                return null;

            try
            {
                using (var stream = new MemoryStream(bytes, false))
                using (var reader = new BinaryReader(stream, Utf8, true))
                {
                    if (reader.ReadInt32() != ModDataVersion) return null;
                    int count = reader.ReadInt32();
                    if (count < 0 || count > MaxEntries || count > (stream.Length - stream.Position) / 8) return null;
                    var result = new Dictionary<string, string>(count, StringComparer.Ordinal);
                    for (int i = 0; i < count; i++)
                    {
                        string key = ReadString(reader);
                        string value = ReadString(reader);
                        if (key == null || result.ContainsKey(key)) return null;
                        result.Add(key, value);
                    }
                    return stream.Position == stream.Length ? result : null;
                }
            }
            catch (Exception ex) when (ex is IOException || ex is InvalidDataException || ex is DecoderFallbackException)
            {
                return null;
            }
        }

        private static void WriteString(BinaryWriter writer, string value)
        {
            int length = value == null ? -1 : Utf8.GetByteCount(value);
            if (writer.BaseStream.Position + sizeof(int) + Math.Max(0, length) > MaxBytes)
                throw new InvalidDataException("Imported mod data exceeds the checkpoint size limit.");
            writer.Write(length);
            if (length > 0) writer.Write(Utf8.GetBytes(value));
        }

        private static string ReadString(BinaryReader reader)
        {
            int length = reader.ReadInt32();
            if (length == -1) return null;
            if (length < 0 || length > reader.BaseStream.Length - reader.BaseStream.Position)
                throw new InvalidDataException("Invalid imported mod data string length.");
            return Utf8.GetString(reader.ReadBytes(length));
        }

        internal static void CaptureCurrencyRates(WorldDatabase db, float[] rates)
        {
            if (rates == null || rates.Length < 4) return;
            var canonical = new double[4];
            for (int i = 0; i < canonical.Length; i++)
            {
                if (!IsVanillaRate(rates[i])) return;
                canonical[i] = rates[i];
            }
            db.CurrencyRates = new CurrencyRatesDto { Rates = canonical, FxDay = db.GameDay };
            db.Sidecars[FxImportKey] = new byte[] { FxImportVersion };
        }

        internal static bool HasImportedCurrencyRates(WorldDatabase db)
            => db.Sidecars.TryGetValue(FxImportKey, out byte[] marker) &&
                marker != null && marker.Length == 1 && marker[0] == FxImportVersion;

        internal static bool TryGetCurrencyRate(WorldDatabase db, int region, bool allowUnmarked, out double rate)
        {
            rate = 0;
            // A damaged marker is never evidence that this is a synthetic world.
            if (!HasImportedCurrencyRates(db) && (!allowUnmarked || db.Sidecars.ContainsKey(FxImportKey)))
                return false;
            var rates = db.CurrencyRates?.Rates;
            if (rates == null || rates.Length != 4 || region < 0 || region >= rates.Length) return false;
            for (int i = 0; i < rates.Length; i++)
                if (!IsVanillaRate(rates[i])) return false;
            rate = rates[region];
            return true;
        }

        internal static float[] ExportCurrencyRates(CurrencyRatesDto authoritative, bool imported, float[] template)
        {
            var rates = authoritative?.Rates;
            if (rates == null || rates.Length < 4) return template;
            for (int i = 0; i < 4; i++)
                if (!IsVanillaRate(rates[i])) return template;
            // Old Embedded imports initialized CurrencyRates from server defaults,
            // even when a different valid exchange vector was already in the template.
            if (!imported && authoritative.FxDay == 1 && rates.Length == 4 &&
                rates[0] == 1d && rates[1] == 0.25d && rates[2] == 0.5d && rates[3] == 2d &&
                template != null && template.Length >= 4 &&
                IsVanillaRate(template[0]) && IsVanillaRate(template[1]) &&
                IsVanillaRate(template[2]) && IsVanillaRate(template[3]))
                return template;
            var result = template != null && template.Length >= 4 ? (float[])template.Clone() : new float[4];
            for (int i = 0; i < 4; i++) result[i] = (float)rates[i];
            return result;
        }

        private static bool IsVanillaRate(double rate) => rate > 0.0001 && rate <= float.MaxValue;
    }
}
