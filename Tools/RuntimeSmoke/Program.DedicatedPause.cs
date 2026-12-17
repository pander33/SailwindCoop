using System.Linq;
using Mono.Cecil;
using SailwindCoop.Net;
using SailwindCoop.Sync;

internal static partial class Program
{
    private static void TestDedicatedPauseParity()
    {
        // A leader can enter the server pause during a local origin shift and then resume
        // before the remainder of the unscaled settle window has elapsed.
        var clock = new WorldPauseClock();
        float scale = 1f;
        bool autoSync = true;
        clock.SetReasons(WorldPauseReason.Settling, ref scale, ref autoSync);
        clock.SetReasons(WorldPauseReason.Settling | WorldPauseReason.Manual, ref scale, ref autoSync);
        clock.SetReasons(WorldPauseReason.Settling, ref scale, ref autoSync);
        Assert(scale == 0f && !autoSync, "server resume ended the local hold early");
        clock.SetReasons(WorldPauseReason.None, ref scale, ref autoSync);
        Assert(scale == 1f && autoSync, "leader did not recover its clock after settling");

        var waitingBoat = new BoatPauseSnapshot();
        var leadingBoat = new BoatPauseSnapshot();
        Assert(leadingBoat.ShouldSend(true, 7u, 3u), "first eligible boat needs a stop pose");
        leadingBoat.MarkSent(7u, 3u);
        Assert(!waitingBoat.ShouldSend(false, 7u, 3u), "awaiting-handover hull must not publish");
        Assert(waitingBoat.ShouldSend(true, 7u, 3u) && !leadingBoat.ShouldSend(true, 7u, 3u),
            "an eligible hull must stop exactly once, even if it missed the global edge");
        waitingBoat.MarkSent(7u, 3u);
        Assert(!waitingBoat.ShouldSend(true, 7u, 3u) && !waitingBoat.ShouldSend(false, 7u, 3u) &&
            waitingBoat.ShouldSend(true, 7u, 3u), "hull returning after shipyard suspension needs a new pose");
        Assert(leadingBoat.ShouldSend(true, 7u, 4u) && leadingBoat.ShouldSend(true, 8u, 3u),
            "old stop cannot satisfy a new bubble assignment");
        leadingBoat = default;
        Assert(leadingBoat.ShouldSend(true, 7u, 3u), "resume/reset must clear the published stop");

        // Verify the compiled Unity entry points without running gameplay in the console.
        using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        {
            MethodDefinition Find(string type, string name) =>
                plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop." + type).Methods.Single(m => m.Name == name);
            bool Calls(MethodDefinition m, string type, string name) =>
                m.Body.Instructions.Any(i => i.Operand is MethodReference r && r.DeclaringType.Name == type && r.Name == name);

            var boat = Find("Sync.BoatSync", "Tick");
            var pausedFlush = Find("Sync.BoatSync", "FlushPausedBoats");
            Assert(Calls(boat, "JoinPause", "get_Active") && Calls(boat, "HostPauseSync", "get_Frozen") &&
                Calls(boat, "BoatSync", "FlushPausedBoats") && Calls(boat, "BoatSync", "ClearPublishedPauseSnapshots") &&
                Calls(pausedFlush, "BoatPauseSnapshot", "ShouldSend") && Calls(pausedFlush, "BoatPauseSnapshot", "MarkSent") &&
                Calls(pausedFlush, "BoatSync", "EmitBoatState") && Calls(pausedFlush, "Vector3", "get_zero"),
                "pause must publish one stationary pose per eligible vessel, including late arrivals");
            var hold = Find("Runtime.CoopBehaviour", "TickHostPause");
            Assert(Calls(hold, "CoopSessionContext", "get_IsBubbleLeader") && Calls(hold, "JoinPause", "SetManual") &&
                Calls(hold, "HostPauseSync", "Tick"), "leader pause omitted clock or input lock");
            var settle = Find("Sync.OriginCatchUp", "SettleHost");
            Assert(Calls(settle, "BubbleClientController", "SendNoticeToOtherMembers") &&
                Calls(settle, "CrestWaterSync", "OnHostOriginJump") && Calls(settle, "JoinPause", "HoldToSettle"),
                "leader must announce the offset and resend phases while settling");
            Assert(Calls(Find("Sync.CrestWaterSync", "OnWavePhases"), "OriginCatchUp", "TryGetHostOriginSteps"),
                "member must account for phases arriving before its origin shift");

            var join = Find("Runtime.CoopMenuUI", "DrawSessionJoined");
            Assert(join.Body.Instructions.Any(i => i.Operand as string == "Admin token...") &&
                Calls(join, "CoopMenuUI", "DrawDedicatedAdminSection"), "joined operator has no admin token entry point");
            Assert(Calls(Find("Runtime.CoopMenuUI", "DrawDedicatedAdminSection"), "DedicatedClientSession", "set_EnteredAdminToken") &&
                Calls(Find("Runtime.CoopBehaviour", "get_CanUseWorldPause"), "DedicatedClientSession", "get_EnteredAdminToken") &&
                Calls(Find("Runtime.CoopBehaviour", "ToggleWorldPause"), "DedicatedClientSession", "get_EnteredAdminToken") &&
                Calls(Find("Runtime.DedicatedClientSession", "Stop"), "DedicatedClientSession", "StopCore") &&
                Calls(Find("Runtime.DedicatedClientSession", "EndLink"), "DedicatedClientSession", "StopCore") &&
                Calls(Find("Runtime.DedicatedClientSession", "StopCore"), "DedicatedClientSession", "set_EnteredAdminToken"),
                "F8 and Escape must share the session token and clear it on disconnect");
        }
    }
}
