using System.Linq;
using Mono.Cecil;
using SailwindCoop.Sync;

internal static partial class Program
{
    private static void TestClassicCalendarReconcile()
    {
        var clock = new ClassicCalendarPolicy();
        int day = 2, notifications = 0;
        bool Apply(int hostDay, bool hasSun = true)
        {
            if (!clock.TryApply(day, hostDay, hasSun, out bool changed)) return false;
            day = hostDay;
            if (changed) notifications++;
            return true;
        }

        Assert(Apply(10, false) && Apply(11) && day == 11 && notifications == 0,
            "restoring a loaded calendar does not age its cargo or roll its journal");
        Assert(!Apply(12, false) && day == 11, "a partial environment packet waits for valid solar state");
        Assert(Apply(12) && Apply(12) && notifications == 1, "host-first midnight emits exactly one native day event");

        // Native Sun.Update predicted the next midnight before the host's frame reached this machine.
        day++;
        notifications++;
        Assert(!Apply(12) && day == 13 && Apply(13) && notifications == 2,
            "native-first midnight keeps its solar hour and does not roll the journal back or replay the event");
        clock.Clear();
        Assert(Apply(4) && day == 4 && notifications == 2, "a different world or session anchors independently");

        using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        {
            var apply = plugin.MainModule.Types.Single(t => t.Name == "EnvironmentSync")
                .Methods.Single(m => m.Name == "OnEnvState");
            string[] calls = apply.Body.Instructions.Select(i => i.Operand).OfType<MethodReference>()
                .Select(method => method.Name).ToArray();
            Assert(calls.Contains("TryApply") && calls.Contains("NewDaySheets") && calls.Contains("InvokeSunNewDayHandlers"),
                "the actual Classic EnvState handler must gate and deliver the native midnight event");
        }
    }
}
