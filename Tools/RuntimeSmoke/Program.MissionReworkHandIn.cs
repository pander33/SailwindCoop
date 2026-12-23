using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Mono.Cecil;

internal static partial class Program
{
    private static void VerifyMissionReworkHandIn()
    {
        WithRuntimeAssembly(asm =>
        {
            const BindingFlags any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

            // One crate at a time: the next one leaves only after the server has settled the last.
            var type = asm.GetType("SailwindCoop.Sync.StagedHandInQueue`1", true).MakeGenericType(typeof(string));
            var queue = Activator.CreateInstance(type, true);
            object Call(string name, params object[] args) => type.GetMethod(name, any).Invoke(queue, args);
            var sent = new List<string>();
            Func<string, uint> send = crate => { if (crate == "gone") return 0u; sent.Add(crate); return (uint)sent.Count; };
            Assert((bool)Call("Start", new[] { "gone", "a", "gone", "b", "c" }, 1f, send) && sent.SequenceEqual(new[] { "a" }) &&
                (bool)Call("Busy", 2f) && (bool)Call("Owns", 1u) && !(bool)Call("Owns", 0u) && !(bool)Call("Owns", 2u),
                "a crate that left the area is skipped and only the first live one is sent");
            Call("Settle", true, 3f, send);
            Assert(sent.SequenceEqual(new[] { "a", "b" }) && (bool)Call("Owns", 2u) && !(bool)Call("Owns", 1u),
                "the next crate follows the receipt");
            Call("Settle", false, 4f, send);
            Assert(sent.Count == 2 && !(bool)Call("Busy", 4f) && !(bool)Call("Owns", 2u), "a refusal stops the rest");
            Assert(!(bool)Call("Start", new[] { "gone" }, 5f, send) && !(bool)Call("Busy", 5f), "nothing to send is reported");
            Assert((bool)Call("Start", new[] { "d", "e" }, 10f, send) && !(bool)Call("Busy", 60f),
                "a lost reply does not hold the button forever");
            Call("Settle", true, 61f, send);
            Assert(sent.Last() == "e", "a late receipt still continues its own hand-in");
            Call("Clear");
            Assert(!(bool)Call("Busy", 61f) && !(bool)Call("Owns", 4u), "leaving the session drops the hand-in");

            // The mod's button abandons the mission when the area holds only other missions' crates.
            var compat = asm.GetType("SailwindCoop.Sync.MissionReworkCompat", true);
            string Click(string caption, int crates, bool vendorDelivers) =>
                compat.GetMethod("ClassifyClick", any).Invoke(null, new object[] { caption, crates, vendorDelivers }).ToString();
            Assert(Click("Deliver all", 2, true) == "HandIn" && Click("Deliver\npartial (1)", 1, true) == "HandIn" &&
                Click("Abandon", 1, true) == "HandIn", "crates of this mission are handed in");
            Assert(Click("Deliver all", 0, true) == "Changed" && Click("Deliver\npartial (2)", 0, false) == "Changed",
                "a stale delivery caption never abandons the mission");
            Assert(Click("Abandon", 0, true) == "Abandon" && Click("(no goods\nin area)", 0, true) == "Abandon" &&
                Click("Abandon", 0, false) == "Vendor" && Click(null, 0, false) == "Vendor",
                "an explicit abandon stays an abandon");
        });

        using (var asm = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        {
            MethodDefinition Find(string type, string name) => asm.MainModule.Types.Single(t => t.Name == type)
                .Methods.Single(m => m.Name == name);
            int Index(MethodDefinition m, string call) => m.Body.Instructions.ToList()
                .FindIndex(i => i.Operand is MethodReference mr && mr.Name == call);
            var send = Find("MissionSync", "SendStagedCrate");
            Assert(Index(send, "TryArmDelivery") >= 0 && Index(send, "TryArmDelivery") < Index(send, "Send") &&
                new[] { "Deliver", "DeliverGood", "DestroyItem", "AbandonMission" }.All(n => Index(send, n) < 0),
                "a staged crate is only requested, never consumed locally");
            var result = Find("MissionSync", "OnMissionDeliverResult");
            Assert(Index(result, "SettleStagedCrate") >= 0 && Index(result, "SettleStagedCrate") < Index(result, "DeliverGood"),
                "a staged receipt is handled before the older delivery replies");
            Assert(Index(Find("MissionSync", "Clear"), "ClearStagedHandIn") >= 0, "a new session starts without an old hand-in");
        }
    }
}
