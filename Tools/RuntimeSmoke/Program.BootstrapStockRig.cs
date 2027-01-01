using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;

internal static partial class Program
{
    // A vessel the server records without its own rig must keep the sails its hull starts with. The save
    // needs a customization object all the same: Shipyard Expansion's CleanLoad reads it unchecked.
    private static void VerifyBootstrapStockRig(Assembly plugin, Type saveObjectType)
    {
        Type synth = plugin.GetType("SailwindCoop.Sync.ClientBootstrapSynthesizer", true);
        Type vesselType = plugin.GetType("SailwindCoop.WorldServer.VesselRecord", true);
        MethodInfo apply = synth.GetMethod("ApplyVesselCustomizationToSaveObject", BindingFlags.NonPublic | BindingFlags.Static);
        object Field(object target, string name) => target.GetType().GetField(name).GetValue(target);

        object Customize(Action<Action<string, object>> fill, object previous = null, bool joining = true)
        {
            object vessel = Activator.CreateInstance(vesselType);
            void Put(string name, object value)
            {
                FieldInfo field = vesselType.GetField(name);
                if (field != null) field.SetValue(vessel, value);
                else vesselType.GetProperty(name).SetValue(vessel, value);
            }
            Put("PrefabIndex", 20);
            fill(Put);
            object saved = System.Runtime.Serialization.FormatterServices.GetUninitializedObject(saveObjectType);
            saveObjectType.GetField("customization").SetValue(saved, previous);
            apply.Invoke(null, new[] { saved, vessel, 1000, new Dictionary<string, string>(), joining, false });
            object customization = Field(saved, "customization");
            Assert(customization != null, "a bootstrap vessel must never carry a null customization");
            Assert(Field(customization, "sails") != null && Field(customization, "partActiveOptions") != null,
                "the bootstrap customization must have its lists");
            return customization;
        }
        int Slots(object customization) => ((bool[])Field(customization, "masts")).Length;
        int Sails(object customization) => ((IList)Field(customization, "sails")).Count;

        object stock = Customize(put => { });
        Assert(Slots(stock) == 0 && Sails(stock) == 0 && ((IList)Field(stock, "partActiveOptions")).Count == 0 &&
            Field(stock, "customColors") == null, "a stock vessel must keep its own sails, parts and colours");

        object painted = Customize(put => put("HullColors", new[] { 3, 4 }));
        var colors = (int[])Field(painted, "customColors");
        Assert(Slots(painted) == 0 && Sails(painted) == 0 && colors.Length == 5 &&
            colors[0] == 3 && colors[1] == 4 && colors[2] == -1 && colors[4] == -1,
            "a partial palette must be safe for native LoadColors and preserve the stock rig");

        // The owner's Save and stop compares the written row with the world record, value by value.
        object exported = Customize(put => { put("HullColors", new[] { 3, 4 }); put("PartLayout", new[] { 1 }); }, joining: false);
        Assert(((int[])Field(exported, "customColors")).Length == 2 && ((IList)Field(exported, "partActiveOptions")).Count == 1,
            "an export must keep the recorded colours and parts as they are");
        MethodInfo merge = synth.GetMethod("MergePartOptions", BindingFlags.NonPublic | BindingFlags.Static);
        string Merge(int[] recorded, bool joining) => string.Join(",",
            (List<int>)merge.Invoke(null, new object[] { recorded, new List<int> { 7, 8, 9 }, joining, false }));
        Assert(Merge(new[] { 1 }, true) == "1,8,9" && Merge(new[] { 1, 2, 3, 4 }, true) == "1,2,3" && Merge(null, true) == "7,8,9",
            "a joining hull completes a short list from its own parts and drops parts it does not have");
        Assert(Merge(new[] { 1 }, false) == "1" && Merge(new[] { 1, 2, 3, 4 }, false) == "1,2,3,4" && Merge(null, false) == "7,8,9",
            "an export takes the hull's parts only when none are recorded");

        // The importer records no custom rig for a hull whose owner took every sail down. Its saved row does.
        object previous = null;
        foreach (bool joining in new[] { true, false })
        {
            previous = Activator.CreateInstance(stock.GetType());
            object parts = Customize(put => put("PartLayout", new[] { 1, 2 }), previous, joining);
            Assert(Slots(parts) == 48 && Sails(parts) == 0 && ((IList)Field(parts, "partActiveOptions")).Count == 2,
                "a bare hull must not get free stock sails back");
        }
        foreach (string key in new[] { "sails", "masts", "partActiveOptions" })
            previous.GetType().GetField(key).SetValue(previous, null);
        Assert(Slots(Customize(put => { }, previous)) == 0, "legacy null lists must be safe for CleanLoad");

        object bare = Customize(put => put("HasCustomRig", true));
        Assert(Slots(bare) == 48 && Sails(bare) == 0, "a rig recorded without sails must still take the stock ones off");
    }
}
