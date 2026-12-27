using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using SailwindCoop.Net;
using SailwindCoop.Server.Contracts;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestSleepCompletionEvents(string root)
    {
        using var host = new WorldServerHost(Path.Combine(root, "warp-events"), new CapturingTransport(),
            new ServerConfig { WorldId = "warp-events", Port = 0 });
        var sleeperId = Guid.NewGuid();
        var sleeperRec = new PlayerRecord { PlayerId = sleeperId, Name = "Sleeper", CurrentNetId = 2 };
        host.Database.Players[sleeperId] = sleeperRec;
        var sleeper = new WorldClientSession { SessionId = 1, NetId = 2, PlayerId = sleeperId, Stage = PeerJoinStage.Playing };
        host.Sessions.ById.Add(1, sleeper);
        var events = new List<SleepWarpCompletedEvent>();
        bool sawClearedSleepState = true;
        using var subscription = host.Events.Subscribe<SleepWarpCompletedEvent>(ev =>
        {
            events.Add(ev);
            if (sleeperRec.IsSleeping) sawClearedSleepState = false;
        });
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(WorldServerHost);
        void Set(string field, object value) => type.GetField(field, flags).SetValue(host, value);
        var check = type.GetMethod("CheckServerSleepWarpCompletion", flags);
        var update = type.GetMethods(flags).Single(m => m.Name == "UpdateServerSleepState" && m.GetParameters().Length == 6);
        void Cycle(double hours, bool rested = false, bool tavern = false, bool interrupted = false)
        {
            events.Clear();
            sawClearedSleepState = true;
            Set("_serverSleepWarpActive", true);
            Set("_clockSleepingCount", (byte)1);
            Set("_warpSleptGameHours", hours);
            Set("_warpTavern", tavern);
            sleeperRec.IsSleeping = true;
            sleeper.SleepPresenceFlags = interrupted ? (byte)0 :
                (byte)(SleepPresenceMsg.InBed | (tavern ? SleepPresenceMsg.Tavern | SleepPresenceMsg.MorningWindow : 0));
            if (rested)
            {
                Set("_warpSleptGameHours", 0.2);
                check.Invoke(host, new object[] { 1000L, 6f, true, false, false });
                Assert(events.Count == 0, "Rested crew must sleep for more than 0.2 game hours at sea");
                Set("_warpSleptGameHours", hours);
            }
            if (interrupted) update.Invoke(host, new object[] { 1000L, false, false, false, false, false });
            for (int i = 0; i < 2; i++)
                check.Invoke(host, new object[] { 1000L, 6f, rested, tavern, false });
            Assert(events.Count == 1 && events[0].ElapsedGameHours == hours && events[0].SleepingPlayers == 1 && sawClearedSleepState,
                "Exactly one sleep event with original duration/count and cleared player sleep state at " + hours);
        }
        Cycle(4.5);
        Cycle(0.21, rested: true);
        Cycle(7, tavern: true);
        Cycle(1, interrupted: true);
    }
}
