using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;

internal static partial class Program
{
    private static void VerifyNightShopHours() => WithRuntimeAssembly(plugin =>
    {
        const BindingFlags any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        var native = Assembly.LoadFrom(GameAssemblyPath());
        var hour = native.GetType("Sun", true).GetField("localTime", any);
        var shops = plugin.GetType("SailwindCoop.Sync.NightShops", true);
        var handler = shops.GetMethod("UseShopHour", any);
        foreach (string name in new[] { "ShopArea", "ShopItemSpawner", "ShipyardDocuments" })
        {
            var code = PatchProcessor.GetOriginalInstructions(native.GetType(name, true).GetMethod("Update", any));
            int count = code.Count;
            var result = ((IEnumerable<CodeInstruction>)handler.Invoke(null, new object[] { code })).ToList();
            Assert(result.Count == count && !result.Any(i => Equals(i.operand, hour)) &&
                result.Count(i => i.operand is MethodInfo m && m.DeclaringType == shops && m.Name == "ShopHour") == 2,
                name + " must compare both opening hours with the world rule");
            bool rejected = false;
            try { handler.Invoke(null, new object[] { result }); }
            catch (TargetInvocationException e) { rejected = e.InnerException is InvalidOperationException; }
            Assert(rejected, name + " without the native reads must stay vanilla");
        }

        // A partial match (only 1 read) must reject without mutating the input instructions.
        var oneRead = new[] { new CodeInstruction(System.Reflection.Emit.OpCodes.Ldfld, hour) };
        bool partialRejected = false;
        try { handler.Invoke(null, new object[] { oneRead }); }
        catch (TargetInvocationException e) { partialRejected = e.InnerException is InvalidOperationException; }
        Assert(partialRejected && oneRead[0].opcode == System.Reflection.Emit.OpCodes.Ldfld && Equals(oneRead[0].operand, hour),
            "a single opening-hour read must reject without mutating instructions");

        // No multiplayer session: the vanilla clock decides.
        var sun = System.Runtime.Serialization.FormatterServices.GetUninitializedObject(native.GetType("Sun", true));
        hour.SetValue(sun, 22f);
        Assert((float)shops.GetMethod("ShopHour", any).Invoke(null, new[] { sun }) == 22f,
            "solo play must keep the vanilla hours");

        // Rule gating: open at night only while actively playing with the roster bit enabled.
        var shouldOpen = shops.GetMethod("ShouldOpenAtNight", any);
        var rosterType = plugin.GetType("SailwindCoop.Net.CrewRosterStateMsg", true);
        var rosterField = rosterType.GetField("ShopsOpenAtNight", any);
        object closedRoster = Activator.CreateInstance(rosterType);
        object openRoster = Activator.CreateInstance(rosterType);
        rosterField.SetValue(openRoster, true);
        Assert(!(bool)shouldOpen.Invoke(null, new object[] { false, null }) &&
            !(bool)shouldOpen.Invoke(null, new object[] { false, openRoster }) &&
            !(bool)shouldOpen.Invoke(null, new object[] { true, null }) &&
            !(bool)shouldOpen.Invoke(null, new object[] { true, closedRoster }) &&
            (bool)shouldOpen.Invoke(null, new object[] { true, openRoster }),
            "NightShops rule must activate only during an active multiplayer session with ShopsOpenAtNight=true");
    });
}
