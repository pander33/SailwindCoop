using System;
using System.Reflection;
using System.Runtime.Serialization;

partial class Program
{
    private static void TestWorldServerClientLifecycleWithoutClassic() => WithRuntimeAssembly(asm =>
    {
        const BindingFlags privateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
        const BindingFlags gameStatic = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

        Type coopType = asm.GetType("SailwindCoop.Runtime.CoopBehaviour", true);
        Type sessionType = asm.GetType("SailwindCoop.Runtime.DedicatedClientSession", true);
        Type phaseType = asm.GetType("SailwindCoop.Runtime.DedicatedClientState", true);
        Type gameType = Type.GetType("GameState, Assembly-CSharp", throwOnError: true);
        var coop = FormatterServices.GetUninitializedObject(coopType);
        var dedicated = FormatterServices.GetUninitializedObject(sessionType);
        var state = sessionType.GetProperty("State");
        var playing = gameType.GetField("playing", gameStatic);
        var loading = gameType.GetField("currentlyLoading", gameStatic);
        object previousPlaying = playing.GetValue(null);
        object previousLoading = loading.GetValue(null);

        bool SoloTicks() => (bool)coopType.GetProperty("CanTickSoloScene", privateInstance).GetValue(coop);
        string Progress() => (string)coopType.GetProperty("JoinProgress").GetValue(coop);
        void SetFlag(string name, bool value) => coopType.GetField(name, privateInstance).SetValue(coop, value);
        void Phase(string name) => state.GetSetMethod(true).Invoke(dedicated, new object[] { Enum.Parse(phaseType, name) });
        void SetDedicated(object value) => coopType.GetProperty("Dedicated").GetSetMethod(true).Invoke(coop, new[] { value });

        try
        {
            playing.SetValue(null, true);
            loading.SetValue(null, false);
            Assert(coopType.GetProperty("Net").GetValue(coop) == null, "must have no Classic transport");
            Assert(SoloTicks() && Progress().Length == 0, "native Solo is not a failed/connecting network session");

            SetDedicated(dedicated);
            Phase("Connecting");
            Assert(!SoloTicks() && Progress() == "Connecting to dedicated server", "ordinary Dedicated connect must reserve the scene");
            Phase("CheckingMods");
            Assert(!SoloTicks() && Progress().StartsWith("Checking compatibility:", StringComparison.Ordinal),
                "Dedicated checking mods is not a legacy prompt");
            Phase("WaitingLiveGrant");
            Assert(!SoloTicks() && Progress().StartsWith("Waiting for the server", StringComparison.Ordinal),
                "server publication must not be inferred from native scene or transport state");
            Phase("Playing");
            Assert(!SoloTicks() && Progress() == "Joined dedicated server", "ready Dedicated is not Solo");

            Phase("Failed");
            SetFlag("_sessionIsDedicated", true);
            Assert(!SoloTicks(), "a classified Dedicated attempt stays isolated even before or after transport");
            SetFlag("_sessionIsDedicated", false);
            SetFlag("_dedicatedSlotSaved", true);
            Assert(!SoloTicks(), "failed Dedicated still owns its staged save slot");
            SetFlag("_dedicatedSlotSaved", false);
            SetFlag("_discardDedicatedWorldOnLoadEnd", true);
            Assert(!SoloTicks(), "a pending staged unload cannot tick Solo systems");
            SetFlag("_discardDedicatedWorldOnLoadEnd", false);
            SetFlag("_loadedDedicatedWorldCopy", true);
            Assert(!SoloTicks(), "a disconnected replica is not a local game");
            SetFlag("_loadedDedicatedWorldCopy", false);
            SetFlag("_fastReconnectInFlight", true);
            Assert(!SoloTicks(), "reconnect keeps the world in its transition");
            SetFlag("_fastReconnectInFlight", false);
            SetFlag("_leavingWorld", true);
            Assert(!SoloTicks(), "scene transition must finish before Solo resumes");
            SetFlag("_leavingWorld", false);
            loading.SetValue(null, true);
            Assert(!SoloTicks(), "locally loading vanilla is not yet a playable scene");
            loading.SetValue(null, false);
            Assert(SoloTicks() && Progress().Length == 0, "finishing unload restores genuine Solo");
        }
        finally
        {
            playing.SetValue(null, previousPlaying);
            loading.SetValue(null, previousLoading);
        }
    });
}
