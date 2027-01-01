using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using System.Security.Cryptography;
using System.Text;

internal static partial class Program
{
    // Frozen compact CLI v2 example. Synthetic identities and DTOs only.
    private static void VerifyPortableOwnerCopy(Assembly plugin, Type save, string tempRoot, bool rigOnly = false)
    {
        const string example =
            @"{""requiredFeatures"":3,""world"":{""worldId"":""owner-smoke"",""worldEpoch"":1,""sourceSchema"":8,""checkpointGeneration"":2," +
            @"""checkpointTick"":12,""throughOperationId"":7,""day"":9,""timeOfDay"":8,""fx"":{""FxDay"":2,""Rates"":[1,1.25,2,3]}," +
            @"""ships"":[],""items"":[{""ItemId"":71,""PrefabIndex"":370,""Placement"":4," +
            @"""VesselId"":""00000000-0000-0000-0000-000000000000"",""ParentItemId"":0,""position"":[0,0,0],""orientation"":[0,0,0,1]," +
            @"""Nailed"":false,""Health"":100,""Amount"":1,""IsSold"":true,""DaysInStorage"":0},{""ItemId"":72,""PrefabIndex"":10," +
            @"""Placement"":0,""VesselId"":""00000000-0000-0000-0000-000000000000"",""ParentItemId"":0,""position"":[0,0,0]," +
            @"""orientation"":[0,0,0,1],""Nailed"":false,""Health"":100,""Amount"":1,""IsSold"":true,""DaysInStorage"":0}],""markets"":null," +
            @"""marketState"":""omitted: no verified vanilla market snapshot"",""omissions"":{""vesselsExcluded"":0," +
            @"""crossVesselMooringsExcluded"":0,""itemsExcluded"":0,""domains"":[""other players and crews, shared wallets," +
            @" contracts and non-vanilla missions"",""mods, custom rigs, plugin files, scene props, chart drawings," +
            @" logs and receipts"",""vessel control transients, weather, event and shelf state, fixtures and scene metadata""]}}," +
            @"""owner"":{""binding"":""OWNER_BINDING"",""balances"":[1234,12,88,0],""CurrentCurrency"":1,""Reputation"":[1,3,200,4,0,0,0," +
            @"0],""Food"":72,""FoodDebt"":8,""Water"":56,""Sleep"":60,""SleepDebt"":51,""Vitamins"":18,""Protein"":16,""Alcohol"":0.25," +
            @"""Tobacco"":0.5,""TobaccoGreen"":1,""TobaccoBlack"":2,""TobaccoBrown"":3,""LastVisitedPort"":2,""SupportKind"":0," +
            @"""SupportVesselId"":""00000000-0000-0000-0000-000000000000"",""SupportBoatIndex"":0,""position"":[12,1,7]," +
            @"""orientation"":[0,0,0,1],""BeltItemIds"":[0,71,0,0,0],""houses"":[201],""missions"":[{""MissionIndex"":1,""OriginPort"":2," +
            @"""DestinationPort"":3,""GoodPrefabIndex"":10,""GoodCount"":2,""TotalPrice"":580,""InsuranceLevel"":0.1,""Distance"":15," +
            @"""DeliveredGoods"":1,""DueDay"":9}],""details"":[{""ItemId"":71,""slot"":1,""MissionIndex"":-1,""ExtraValues"":[4,3,2,1,0]}," +
            @"{""ItemId"":72,""slot"":-1,""MissionIndex"":1,""ExtraValues"":[0,1,2,3,4]}]}}";
        // A DTO-only fixture must exercise the loaded types themselves, not assert a global game build.
        Assert(save.Name == "SaveContainer" && save.GetField("savedObjects") != null &&
            save.GetField("savedPrefabs") != null && save.GetField("playerReputation")?.FieldType == typeof(int[]),
            "Native owner DTO lacks the required container and player field layout.");
        var reader = plugin.GetType("SailwindCoop.WorldServer.PortableTransferReader", true);
        var author = plugin.GetType("SailwindCoop.Sync.PortableTransferAuthoring", true);
        var writer = plugin.GetType("SailwindCoop.Sync.ClientBootstrapSynthesizer", true);
        const BindingFlags hidden = BindingFlags.NonPublic | BindingFlags.Static;
        object Call(Type t, string method, params object[] args) => t.GetMethod(method, hidden).Invoke(null, args);
        object Get(object obj, string field) => obj.GetType().GetField(field, BindingFlags.Public |
            BindingFlags.NonPublic | BindingFlags.Instance).GetValue(obj);
        Guid owner = Guid.NewGuid();
        string payload = example.Replace("OWNER_BINDING", (string)Call(reader, "OwnerBinding", "owner-smoke", owner));
        string hash;
        using (var sha = SHA256.Create())
            hash = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(payload))).Replace("-", "");
        string envelope = "{\"format\":\"sailwind-world-transfer.v2\",\"mode\":\"owner-copy\",\"payloadSha256\":\"" +
            hash + "\",\"payload\":" + payload + "}";
        object transfer = Call(reader, "Parse", Encoding.UTF8.GetBytes(envelope));
        // This fixture proves the loaded DTO projection/roundtrip only. The F8 action
        // must still refuse it before touching unverified live scene/prefab registries.
        Assert(!(bool)Call(author, "get_SupportsNativeCopy"),
            "F8 must not show unverified native authoring on an unqualified live build.");
        bool unsupportedSceneRejected = false;
        try { Call(author, "BuildContainer", transfer); }
        catch (TargetInvocationException e) when (e.InnerException is InvalidDataException failure &&
            failure.Message.StartsWith("Native copy is not available", StringComparison.Ordinal))
        { unsupportedSceneRejected = true; }
        Assert(unsupportedSceneRejected, "F8 native owner projection did not reject an unverified live scene.");
        object bootstrap = Get(transfer, "Bootstrap");
        object pilot = Get(Get(bootstrap, "Player"), "SupportPos");
        object rotation = Get(Get(bootstrap, "Player"), "SupportRot");
        var native = FormatterServices.GetUninitializedObject(save);
        Call(writer, "ResetPersonalState", native);
        save.GetField("day").SetValue(native, 9);
        save.GetField("time").SetValue(native, 8f);
        save.GetField("currencyRates").SetValue(native, Get(transfer, "Rates"));
        Call(author, "ApplyOwner", native, transfer);
        var objects = (IList)Get(native, "savedObjects");
        var type = objects.GetType().GetGenericArguments()[0];
        objects.Add(Activator.CreateInstance(type, pilot, rotation, rotation, 0, false, 0f, 0f, 0f, null, null, null));
        objects.Add(Activator.CreateInstance(type, pilot, rotation, rotation, 201, true, 0f, 0f, 0f, null, null, null));
        // A stock hull and dock rope both have a null customization block and
        // extraSetting=true. Neither may be mistaken for the other on re-import.
        objects.Add(Activator.CreateInstance(type, pilot, rotation, rotation, 10, true, 0f, 0f, 1f, null, null, null));
        objects.Add(Activator.CreateInstance(type, pilot, rotation, rotation, 11, true, 0f, 0f, 0f, null, null, null));
        var prefabs = (IList)Get(native, "savedPrefabs");
        foreach (object item in (IList)Get(bootstrap, "Items"))
            prefabs.Add(Call(author, "ProjectItem", item, null, pilot));
        Assert((int)Get(prefabs[0], "prefabIndex") == 370 && (int)Get(prefabs[0], "inventorySlot") == 1 &&
            (int)Get(prefabs[0], "itemParentObject") == 0 &&
            (float)Get(Get(prefabs[0], "position"), "x") == 12 && (float)Get(prefabs[0], "extraValue0") == 4 &&
            (int)Get(prefabs[1], "itemMissionIndex") == 1 && (int)Get(prefabs[1], "inventorySlot") == -1 &&
            ((int[])Get(native, "playerReputation")).Length == 4, "Owner slot, native item or reputation projection changed.");
        byte[] bytes = (byte[])Call(writer, "SerializeContainer", native);
        Call(author, "VerifyNativeCopy", native, bytes);
        bool rejected = false;
        try { Call(author, "VerifyNativeCopy", native, bytes.Take(14).ToArray()); }
        catch (TargetInvocationException e) when (e.InnerException is InvalidDataException) { rejected = true; }
        Assert(rejected, "Incomplete native copy passed verification.");
        var importer = plugin.GetType("SailwindCoop.WorldServer.VanillaSaveImporter", true).GetMethod("TryImportToDatabase");
        object[] import = { bytes, "test-reimport", null, null, null };
        Assert((bool)importer.Invoke(null, import), "Generated native owner copy failed independent import.");
        var parsed = import[3];
        Assert(((int[])Get(parsed, "PlayerCurrency"))[0] == 1234 && (float)Get(parsed, "TobaccoBrown") == 3 &&
            (float)Get(parsed, "FoodDebt") == 8 && ((IList)Get(parsed, "SavedMissions")).Count == 1 &&
            ((IDictionary)Get(import[2], "Items")).Count == 2 && ((IDictionary)Get(import[2], "OwnedHouses")).Count == 1,
            "Native owner copy lost wallet, needs, mission, house or items.");
        VerifyDetachedDockRopes(plugin, native, pilot, rotation);
        VerifyPortableMarketCopy(plugin, native);
        var ships = (IDictionary)Get(import[2], "Vessels");
        Assert(ships.Count == 1 && ((IList)Get(ships.Values.Cast<object>().Single(), "Moorings")).Count == 1,
            "An attached rope incorrectly became a second factory hull.");
        object custom = Activator.CreateInstance(type.GetField("customization").FieldType);
        objects.Add(Activator.CreateInstance(type, pilot, rotation, rotation, 20, true, 0f, 0f, 1f, null, null, custom));
        var mixed = (byte[])Call(writer, "SerializeContainer", native);
        Call(author, "VerifyNativeCopy", native, mixed);
        object[] mixedImport = { mixed, "test-reimport-mixed", null, null, null };
        Assert((bool)importer.Invoke(null, mixedImport) && ((IDictionary)Get(mixedImport[2], "Vessels")).Count == 2,
            "Adding a custom rig hid a factory hull.");
        VerifyOwnerRigRoundtrip(plugin, native, objects[objects.Count - 1], transfer, tempRoot);
        if (rigOnly) return;
        VerifyBootstrapStockRig(plugin, type);
        string folder = Path.Combine(tempRoot, "owner-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        Call(author, "PublishNewFile", folder, transfer, bytes, (Func<bool>)(() => true));
        string refusedFolder = Path.Combine(folder, "stale");
        Directory.CreateDirectory(refusedFolder);
        bool staged = false;
        rejected = false;
        try
        {
            Call(author, "PublishNewFile", refusedFolder, transfer, bytes, (Func<bool>)(() =>
            {
                string stage = Directory.GetFiles(refusedFolder, "*.stage-*").Single();
                staged = new FileInfo(stage).Length == bytes.Length && Directory.GetFiles(refusedFolder, "*.save").Length == 0;
                return false;
            }));
        }
        catch (TargetInvocationException e) when (e.InnerException is InvalidDataException) { rejected = true; }
        Assert(staged && rejected && Directory.GetFiles(refusedFolder).Length == 0,
            "Stale owner/slot approval did not deny the final move or remove its stage.");
        string published = Path.Combine(folder, "OwnerCopy-" + hash.Substring(0, 16) + ".save");
        Assert(File.ReadAllBytes(published).SequenceEqual(bytes), "Published bytes differ.");
        rejected = false;
        try { Call(author, "PublishNewFile", folder, transfer, bytes, (Func<bool>)(() => true)); }
        catch (TargetInvocationException e) when (e.InnerException is IOException) { rejected = true; }
        Assert(rejected && Directory.GetFiles(folder).Length == 1 && File.ReadAllBytes(published).SequenceEqual(bytes),
            "Native publication replaced a file or leaked its stage.");
    }
}
