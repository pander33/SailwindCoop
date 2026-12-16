using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestVanillaExportStateCheckpoint(string tempRoot)
    {
        const string key = "test." + "\u8239";
        const string value = "\u0432\u043E\u0434\u0430";
        var legacy = WorldDatabase.CreateDefault("legacy-fx");
        var templateFx = new[] { 1.25f, 4f, 2.5f, 3f };
        Assert(!VanillaExportState.HasImportedCurrencyRates(legacy) &&
               VanillaExportState.ExportCurrencyRates(legacy.CurrencyRates, false, templateFx).SequenceEqual(templateFx),
            "An old world with uninitialized FX should retain valid template rates");
        Assert(VanillaExportState.ExportCurrencyRates(legacy.CurrencyRates, false, new float[4])
                   .SequenceEqual(new[] { 1f, 0.25f, 0.5f, 2f }),
            "The database defaults remain usable when the template has no valid rates");

        var db = WorldDatabase.CreateDefault("vanilla-export-state");
        db.GameDay = 7;
        Assert(VanillaExportState.ReadModData(db) == null, "Old checkpoints must not require the vanilla sidecar");
        var source = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [key] = value, ["Null"] = null, ["Empty"] = "",
        };
        VanillaExportState.CaptureModData(db, source);
        VanillaExportState.CaptureCurrencyRates(db, new[] { 1.25f, 0.5f, 2.25f, 4f });
        source[key] = "changed";
        using var checkpoints = new CheckpointWriter(Path.Combine(tempRoot, db.WorldId));
        checkpoints.AcquireWorldLock();
        // An intentional day-one import of the exact default FX must override a
        // different export template after checkpoint reload, unlike a legacy DB.
        VanillaExportState.CaptureCurrencyRates(legacy, new[] { 1f, 0.25f, 0.5f, 2f });
        Assert(legacy.CurrencyRates.FxDay == 1, "Expected a new day-one import");
        using (var provenance = new CheckpointWriter(Path.Combine(tempRoot, legacy.WorldId)))
        {
            provenance.AcquireWorldLock();
            provenance.WriteCheckpoint(legacy.CloneSnapshot(), Array.Empty<OperationReceiptRecord>());
            Assert(provenance.TryLoadLatestValid(out var sourced, out _, out _) &&
                   VanillaExportState.HasImportedCurrencyRates(sourced) &&
                   VanillaExportState.ExportCurrencyRates(sourced.CurrencyRates, true, templateFx)
                       .SequenceEqual(new[] { 1f, 0.25f, 0.5f, 2f }),
                "Imported default rates must remain authoritative after restart");
        }
        checkpoints.WriteCheckpoint(db.CloneSnapshot(), Array.Empty<OperationReceiptRecord>());
        Assert(checkpoints.TryLoadLatestValid(out var loaded, out _, out _), "Could not reload the roundtrip checkpoint");
        var storage = VanillaExportState.ReadModData(loaded);
        Assert(storage.Count == 3 && storage[key] == value && storage["Null"] == null && storage["Empty"] == "",
            "vanilla_moddata lost or aliased the original dictionary");
        var rates = new[] { 1f, 1f, 1f, 1f, 6f };
        var exported = VanillaExportState.ExportCurrencyRates(loaded.CurrencyRates, VanillaExportState.HasImportedCurrencyRates(loaded), rates);
        Assert(exported.SequenceEqual(new[] { 1.25f, 0.5f, 2.25f, 4f, 6f }) && rates[0] == 1f &&
               db.CurrencyRates.FxDay == loaded.CurrencyRates.FxDay, "FX checkpoint or export was not authoritative");
        Assert(!Encoding.UTF8.GetString(loaded.BuildJoinBootstrapRaw(Guid.Empty, loaded.ServerTick)).Contains(key),
            "Private sidecar key must never be embedded in the join bootstrap");
    }
}
