using System.Linq;
using System.Reflection;
using Mono.Cecil;
using Mono.Cecil.Cil;
using SailwindCoop.Sync;

internal static partial class Program
{
    private static void VerifyClassicZeroPayoutReward()
    {
        Assert(WalletShare.Each(1, 3) == 0 && WalletShare.HostKeeps(1, 3) == 1,
            "a legitimate one-coin delivery can give a guest zero coins");
        var progress = typeof(WalletShare).GetMethod("CompletedNativeDelivery", BindingFlags.Static | BindingFlags.NonPublic);
        Assert(progress != null, "Classic zero-payout producer needs a native progress check");
        bool Advanced(int before, int after, int total) => (bool)progress.Invoke(null, new object[] { before, after, total });
        Assert(Advanced(0, 1, 1) && Advanced(1, 2, 4) &&
            !Advanced(0, 0, 4) && !Advanced(1, 0, 4) && !Advanced(0, 2, 4) && !Advanced(4, 5, 4),
            "only one real partial or final delivery authorizes a zero total payout");
        using (var game = AssemblyDefinition.ReadAssembly(GameAssemblyPath()))
        using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        {
            bool Calls(MethodDefinition m, string name) =>
                m.Body.Instructions.Any(i => i.Operand is MethodReference call && call.Name == name);
            bool Field(MethodDefinition m, Code op, string name) =>
                m.Body.Instructions.Any(i => i.OpCode.Code == op && i.Operand is FieldReference field && field.Name == name);
            var native = game.MainModule.GetType("Mission").Methods.Single(m => m.Name == "DeliverGood");
            var read = game.MainModule.GetType("Mission").Methods.Single(m => m.Name == "GetDeliveredCount");
            var complete = game.MainModule.GetType("PlayerMissions").Methods.Single(m => m.Name == "CompleteMission");
            var end = game.MainModule.GetType("Mission").Methods.Single(m => m.Name == "EndMission");
            Assert(Calls(complete, "EndMission") && !complete.Body.Instructions.Concat(end.Body.Instructions).Any(i =>
                i.OpCode.Code == Code.Stfld && i.Operand is FieldReference changed && changed.Name == "deliveredGoods"),
                "clearing the final journal slot does not reset progress on the referenced native mission");
            Assert(native.Body.Instructions.Any(i => i.OpCode.Code == Code.Stfld && i.Operand is FieldReference field && field.Name == "deliveredGoods") &&
                read.Body.Instructions.Any(i => i.OpCode.Code == Code.Ldfld && i.Operand is FieldReference found && found.Name == "deliveredGoods"),
                "the supported native method advances the same field used for the zero-reward proof");
            var patch = plugin.MainModule.Types.Single(t => t.Name == "MissionPatches");
            var pre = patch.Methods.Single(m => m.Name == "PreDeliver");
            var post = patch.Methods.Single(m => m.Name == "PostDeliver");
            var sync = plugin.MainModule.Types.Single(t => t.Name == "MissionSync");
            var forward = sync.Methods.Single(m => m.Name == "ForwardReward" && m.Parameters.Count == 2);
            var receive = sync.Methods.Single(m => m.Name == "OnMissionReward");
            Assert(Calls(pre, "GetDeliveredCount") && Calls(post, "GetDeliveredCount") &&
                Calls(post, "CompletedNativeDelivery") && Calls(post, "ForwardReward") &&
                Calls(forward, "IsP2PHost") && Calls(forward, "get_IsClassicZeroDelivery"),
                "native producer proves progress and limits the new zero payout to Classic");
            Assert(Calls(receive, "get_IsClassicZeroDelivery") && Calls(receive, "get_IsPreparedActorLog") &&
                Calls(receive, "ChangeReputation") && Calls(receive, "RecordDeliveryLogs") && Calls(receive, "SaveGuestProfileNow"),
                "zero share uses existing Classic reputation, log and guest profile projection");
            var reward = plugin.MainModule.GetType("SailwindCoop.Net.MissionRewardMsg");
            Assert(Field(pre, Code.Ldfld, "missionIndex") && Field(post, Code.Stfld, "NativeMissionSlot") &&
                Field(forward, Code.Ldfld, "NativeMissionSlot") &&
                !Field(reward.Methods.Single(x => x.Name == "Serialize"), Code.Ldfld, "NativeMissionSlot"),
                "the Dedicated native hand-in forwards the actual journal slot without changing Classic reward bytes");
        }
    }
}
