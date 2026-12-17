using System.Linq;
using Mono.Cecil;
using SailwindCoop.Sync;

internal static partial class Program
{
    private static void TestClassicCalendarReconcile()
    {
        var clock = new ClassicCalendarPolicy();
        int day = 2, notifications = 0;
        bool Apply(int hostDay, bool hasSun = true, bool photoMode = false)
        {
            if (!clock.TryApply(day, hostDay, hasSun && !photoMode, out bool changed)) return false;
            day = hostDay;
            if (changed) notifications++;
            return true;
        }

        Assert(!Apply(10, false) && day == 2 && Apply(11) && day == 11 && notifications == 0,
            "a first packet without its hour cannot mutate the day; restoring the full calendar has no new-day effects");
        Assert(!Apply(12, false) && day == 11, "a partial environment packet waits for valid solar state");
        Assert(Apply(12) && Apply(12) && notifications == 1, "host-first midnight emits exactly one native day event");

        // Native Sun.Update predicted the next midnight before the host's frame reached this machine.
        day++;
        notifications++;
        Assert(!Apply(12) && day == 13 && Apply(13) && notifications == 2,
            "native-first midnight keeps its solar hour and does not roll the journal back or replay the event");
        Assert(!Apply(14, photoMode: true) && day == 13 && notifications == 2,
            "photo mode cannot apply midnight while keeping the equally old local presentation hour");
        Assert(Apply(14) && day == 14 && notifications == 3 && Apply(14) && notifications == 3,
            "the first real clock after photo mode delivers exactly one new day");

        clock.Clear();
        Assert(!Apply(3, false) && !Apply(4, photoMode: true) && day == 14 &&
            Apply(5) && day == 5 && notifications == 3, "rejoin anchors independently only after a real solar clock");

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
