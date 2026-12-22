using System;
using System.Collections;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;

internal static partial class Program
{
    private static void VerifyWorldServerDiceClient() => WithRuntimeAssembly(asm =>
    {
        const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;
        var coopType = asm.GetType("SailwindCoop.Runtime.CoopBehaviour", true);
        var sessionType = asm.GetType("SailwindCoop.Runtime.DedicatedClientSession", true);
        var diceType = asm.GetType("SailwindCoop.Sync.DiceSync", true);
        var clock = Activator.CreateInstance(asm.GetType("SailwindCoop.Net.NetClock", true));
        var authority = Activator.CreateInstance(asm.GetType("SailwindCoop.Sync.CoopSessionContext", true));
        var session = Activator.CreateInstance(sessionType, authority, null, null, clock);
        var dice = Activator.CreateInstance(diceType, clock);
        var root = FormatterServices.GetUninitializedObject(coopType);
        coopType.GetProperty("Dedicated").SetValue(root, session);
        var instance = coopType.GetProperty("Instance");
        var previous = instance.GetValue(null);
        var clientState = sessionType.GetProperty("State");
        var committed = sessionType.GetField("_joinCommitted", Hidden);
        var peerField = sessionType.GetField("_serverPeer", Hidden);
        var peer = FormatterServices.GetUninitializedObject(peerField.FieldType);
        var stale = FormatterServices.GetUninitializedObject(peerField.FieldType);
        var connectionState = peerField.FieldType.GetProperty("ConnectionState").PropertyType;
        var connected = peerField.FieldType.GetFields(Hidden | BindingFlags.Public).Single(f => f.FieldType == connectionState);
        connected.SetValue(peer, Enum.Parse(connectionState, "Connected"));
        connected.SetValue(stale, Enum.Parse(connectionState, "Connected"));
        peerField.SetValue(session, peer);

        var stateType = asm.GetType("SailwindCoop.Net.DiceStateMsg", true);
        var phaseType = asm.GetType("SailwindCoop.Sync.DicePhase", true);
        var msgBaseline = asm.GetType("SailwindCoop.Net.DiceBaselineMsg", true);
        var msgJournal = asm.GetType("SailwindCoop.Net.DiceJournalMsg", true);
        var journal = diceType.GetField("JournalText");
        var count = diceType.GetProperty("TableCount");
        var receive = diceType.GetMethod("Receive");
        var request = diceType.GetMethod("Request");
        var requestId = diceType.GetField("requestId", Hidden);
        var actionType = asm.GetType("SailwindCoop.Net.DiceAction", true);

        void State(string state) => clientState.SetValue(session, Enum.Parse(clientState.PropertyType, state));
        void Message(object msg, object from) => receive.Invoke(dice, new[] { msg, from });
        int Count() => (int)count.GetValue(dice);
        void Table(uint revision, string phase, object from)
        {
            var msg = Activator.CreateInstance(stateType);
            stateType.GetField("TableId").SetValue(msg, 35u);
            stateType.GetField("Revision").SetValue(msg, revision);
            stateType.GetField("Phase").SetValue(msg, Convert.ToByte(Enum.Parse(phaseType, phase)));
            Message(msg, from);
        }
        void Journal(string text, object from)
        {
            var msg = Activator.CreateInstance(msgJournal);
            msgJournal.GetField("Text").SetValue(msg, text);
            Message(msg, from);
        }
        void Baseline(uint revision, object from)
        {
            var msg = Activator.CreateInstance(msgBaseline);
            msgBaseline.GetField("Tables").SetValue(msg, Array.Empty<uint>());
            msgBaseline.GetField("Revision").SetValue(msg, revision);
            Message(msg, from);
        }

        try
        {
            instance.SetValue(null, root);
            State("WaitingCatchUp");
            Table(1, "Lobby", peer);
            Assert(Count() == 0, "A waiting scene is not an allowed packet application context");
            object position = Activator.CreateInstance(request.GetParameters()[5].ParameterType);
            request.Invoke(dice, new[] { null, Enum.Parse(actionType, "Place"), (object)(byte)0, true, (ushort)1, position, 0f, (ushort)0 });
            Assert((uint)requestId.GetValue(dice) == 0u, "Provisional input does not consume an operation number or run a local game");

            State("Playing");
            Table(1, "Lobby", peer);
            Assert(Count() == 0, "The Playing enum alone does not publish the world");
            committed.SetValue(session, true);

            const string historyUnavailable = "Match history is not available on this WorldServer.";
            Assert((string)journal.GetValue(dice) == historyUnavailable, "A server without a history producer must not claim there were no matches");
            Journal("Old server history", stale);
            Assert((string)journal.GetValue(dice) == historyUnavailable, "A retired peer cannot add past results");
            Journal("Completed matches: 1", peer);
            Journal("", peer);
            Assert((string)journal.GetValue(dice) == "Completed matches: 1",
                "A compatible server's real history remains available and an empty packet does not erase it");

            Table(2, "Lobby", stale);
            Assert(Count() == 0, "A retired peer cannot add a table");
            Table(7, "Completed", peer);
            Table(6, "Lobby", peer);
            var view = ((IEnumerable)diceType.GetProperty("Tables").GetValue(dice)).Cast<object>().Single();
            var shown = view.GetType().GetField("State").GetValue(view);
            Assert((uint)stateType.GetField("Revision").GetValue(shown) == 7u, "An older state cannot undo the canonical result");
            Baseline(6, peer);
            Baseline(8, stale);
            Assert(Count() == 1, "Neither an earlier cut nor a retired peer can remove a current table");
            Baseline(8, peer);
            Assert(Count() == 0, "The current server's full baseline removes tables outside the visible bubble");

            Table(9, "Lobby", peer);
            Table(10, "Removed", peer);
            Assert(Count() == 0, "A committed server removal disposes the table's projection");

            peerField.SetValue(session, stale);
            Table(99, "Cancelled", peer);
            Assert(Count() == 0, "A formerly valid peer cannot restore a retired projection");
            Table(11, "Lobby", stale);
            Assert(Count() == 1, "The new admitted peer can restore the projection");
            var freshDice = Activator.CreateInstance(diceType, clock);
            Assert((string)journal.GetValue(freshDice) == historyUnavailable,
                "A new projection does not inherit the previous history");
        }
        finally { instance.SetValue(null, previous); }
    });
}
