using System;
using System.Linq;
using System.Reflection;
using Mono.Cecil;
using Mono.Cecil.Cil;

internal static partial class Program
{
    private static void VerifyMissionRewardRoute()
    {
        using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        {
            int Index(MethodDefinition m, string name) => m.Body.Instructions.ToList().FindIndex(i =>
                i.Operand is MethodReference call && call.Name == name);
            bool Calls(MethodDefinition m, string name) => Index(m, name) >= 0;
            bool Field(MethodDefinition m, Code op, string name) =>
                m.Body.Instructions.Any(i => i.OpCode.Code == op && i.Operand is FieldReference field && field.Name == name);
            var patch = plugin.MainModule.Types.Single(t => t.Name == "MissionPatches");
            var pre = patch.Methods.Single(m => m.Name == "PreDeliver");
            var post = patch.Methods.Single(m => m.Name == "PostDeliver");
            var sync = plugin.MainModule.Types.Single(t => t.Name == "MissionSync");
            MethodDefinition Find(string name) => sync.Methods.Single(m => m.Name == name);
            var forward = Find("ForwardReward");
            var receive = Find("OnMissionReward");

            bool Classic(MemberReference member) => member != null &&
                (member.DeclaringType?.Name == "CoopNet" || member.FullName.Contains("SailwindCoop.Net.CoopNet"));
            var all = sync.NestedTypes.Concat(patch.NestedTypes).Concat(new[] { sync, patch }).ToArray();
            Assert(!all.SelectMany(t => t.Fields).Any(x => x.FieldType.Name == "CoopNet") &&
                !all.SelectMany(t => t.Methods).Any(m => m.Parameters.Any(p => p.ParameterType.Name == "CoopNet") ||
                    m.HasBody && m.Body.Instructions.Any(i => Classic(i.Operand as MemberReference))) &&
                !sync.Methods.Any(m => m.Name == "SendBaseline" || m.Name == "OnMissionJournal" || m.Name == "SaveGuestProfileNow"),
                "missions keep no Classic transport, journal mirror or guest profile save");

            Assert(Calls(Find("Tick"), "TickCanonicalMissionAccept") && Calls(Find("Tick"), "SendCrewMissionSnapshot") &&
                Calls(Find("OnCrewMissionState"), "IsServerPushInDedicated") &&
                Calls(Find("OnCrewMissionState"), "ApplyFreightProjection") &&
                Calls(Find("OnCrewMissionState"), "ApplyJournal") &&
                Calls(Find("OnMissionAccept"), "IsPeerInLeaderCrew") &&
                Calls(Find("OnMissionAbandon"), "IsPeerInLeaderCrew") &&
                Calls(Find("OnMissionDeliver"), "IsPeerInLeaderCrew") &&
                Calls(Find("OnMissionDeliver"), "BlocksNativeFreightDelivery"),
                "the server journal, cargo projection and native hand-in gates remain wired");

            // Producer: take the native credit back, flush other wallet changes, then report the reward.
            int session = Index(forward, "get_IsDedicatedPlaying"), report = Index(forward, "SendCrewMissionSnapshot"),
                flush = Index(forward, "FlushDedicatedDelta"), send = Index(forward, "Send");
            int debit = forward.Body.Instructions.ToList().FindIndex(i => i.OpCode.Code == Code.Stind_I4 || i.OpCode.Code == Code.Stelem_I4);
            Assert(Calls(post, "ForwardReward") && session >= 0 && session < report && report < debit &&
                debit < flush && flush < send,
                "the native credit must leave the wallet before its other changes and the reward are sent");

            // Receiver: only the server's own push; the wallet itself changes through the server's snapshot.
            int push = Index(receive, "IsServerPushInDedicated"), log = Index(receive, "RecordDeliveryLogs");
            Assert(push >= 0 && push < log && Calls(receive, "ChangeReputation") && Calls(receive, "PlayNotif") &&
                !receive.Body.Instructions.Any(i => i.OpCode.Code == Code.Stind_I4 || i.OpCode.Code == Code.Stelem_I4),
                "a reward notice must not add money a second time");

            var reward = plugin.MainModule.GetType("SailwindCoop.Net.MissionRewardMsg");
            Assert(Field(pre, Code.Ldfld, "missionIndex") && Field(post, Code.Stfld, "NativeMissionSlot") &&
                Field(forward, Code.Ldfld, "NativeMissionSlot") &&
                !Field(reward.Methods.Single(x => x.Name == "Serialize"), Code.Ldfld, "NativeMissionSlot"),
                "the native hand-in reports the actual journal slot without changing the reward bytes");
        }

        WithRuntimeAssembly(assembly =>
        {
            const BindingFlags any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            var sync = assembly.GetType("SailwindCoop.Sync.MissionSync", true);
            var instance = sync.GetProperty("Instance");
            object previous = instance.GetValue(null);
            var gold = Type.GetType("PlayerGold, Assembly-CSharp", true).GetField("currency");
            object previousGold = gold.GetValue(null);
            try
            {
                object active = Activator.CreateInstance(sync, nonPublic: true);
                Type type = assembly.GetType("SailwindCoop.Net.MissionRewardMsg", true);
                object reward = Activator.CreateInstance(type);
                type.GetField("Region").SetValue(reward, 0);
                type.GetField("Amount").SetValue(reward, 25);
                var wallet = new[] { 100, 0, 0, 0 };
                gold.SetValue(null, wallet);
                // A forwarded slot passes the leader check, so only the session check protects the wallet.
                foreach (int slot in new[] { -1, 0 })
                {
                    sync.GetField("_forwardedSlot", any).SetValue(active, slot);
                    sync.GetMethod("ForwardReward", any).Invoke(active, new[] { reward });
                    Assert((int)type.GetField("Amount").GetValue(reward) == 25 && wallet[0] == 100 &&
                        !(bool)sync.GetField("_forwardedReward", any).GetValue(active),
                        "a solo delivery keeps its whole native reward");
                }
            }
            finally
            {
                gold.SetValue(null, previousGold);
                instance.SetValue(null, previous);
            }
        });
    }
}
