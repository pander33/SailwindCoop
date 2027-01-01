using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

internal static partial class Program
{
    private static void VerifySharedMissionOffices()
    {
        using (var vanilla = AssemblyDefinition.ReadAssembly(GameAssemblyPath()))
        {
            var office = vanilla.MainModule.GetType("IslandMissionOffice");
            var cycle = office.Methods.Single(m => m.Name == "MarketCycle");
            Assert(cycle.Parameters.Count == 0 && cycle.Body.Instructions.Any(i => i.Operand is MethodReference m && m.Name == "PurchaseGood") &&
                office.Fields.Single(f => f.Name == "slot").FieldType.FullName == "System.Int32" &&
                office.Methods.Single(m => m.Name == "AcceptMission").Parameters.Single().Name == "mission",
                "the game's office still takes its goods from the port's stock in MarketCycle and keeps its next place in slot");
            var callers = vanilla.MainModule.Types.Where(t => t.Name != "IslandMissionOffice").SelectMany(t => t.Methods)
                .Where(m => m.HasBody && m.Body.Instructions.Any(i => i.Operand is MethodReference c &&
                    c.DeclaringType.Name == "IslandMissionOffice" && (c.Name == "AcceptMission" || c.Name == "LoadData")))
                .Select(m => m.Name).ToArray();
            Assert(callers.Contains("AcceptMission"), "an accepted contract still empties the office");
        }
        using (var compiled = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        {
            var market = compiled.MainModule.Types.Single(t => t.Name == "MarketSync");
            string[] Calls(MethodDefinition m) => m.Body.Instructions.Select(i => i.Operand).OfType<MethodReference>().Select(m2 => m2.Name).ToArray();
            string[] MarketCalls(string name) => Calls(market.Methods.Single(m => m.Name == name));
            var patches = compiled.MainModule.Types.Single(t => t.Name == "MarketPatches");
            var hooked = patches.Methods.Single(m => m.Name == "Apply").Body.Instructions.Where(i => i.OpCode.Code == Code.Ldstr)
                .Select(i => (string)i.Operand).ToArray();
            Assert(hooked.Contains("AcceptMission") && hooked.Contains("BeforeOfficeCycle") && hooked.Contains("BeforeContractTaken"),
                "the office's exchange and accepted contracts go through the shared market");
            Assert(MarketCalls("CanAdvanceOffice").Contains("IsEconomyAuthority"), "only the market leader runs the offices");
            var publish = MarketCalls("TickHost");
            Assert(publish.Contains("CollectChangedOffices") && publish.ToList().IndexOf("CollectChangedOffices") < publish.ToList().LastIndexOf("Send"),
                "the leader publishes offices together with the stock");
            var receive = MarketCalls("OnEconomyState").ToList();
            Assert(receive.IndexOf("ReceiveOffices") > receive.IndexOf("PaintMarkets") && receive.IndexOf("PaintMarkets") >= 0,
                "every player takes over the server's offices");
            Assert(MarketCalls("Tick").Contains("CheckPaintedOffices"), "a reloaded office takes the server's goods again");
            Assert(MarketCalls("Clear").Contains("ClearOffices"), "the next session starts without the old world's offices");
        }
    }
}
