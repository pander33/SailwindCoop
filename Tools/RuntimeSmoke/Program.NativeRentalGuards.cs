using System;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using Mono.Cecil;

internal static partial class Program
{
    private static void VerifyNativeRentalGuards()
    {
        using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        {
            var names = plugin.MainModule.Types.Single(t => t.Name == "EconomyOverhaulCompat").Methods
                .Single(m => m.Name == "GuardNativeRentals").Body.Instructions.Select(i => i.Operand as string)
                .Where(s => s != null).ToArray();
            Assert(new[] { "Rent", "Return", "ForcedEnd", "Bankruptcy", "Sank", "SinkAndCharge", "TakenByLender", "EndForUninstall" }
                .All(names.Contains), "every native call that settles a rental needs its guard");
        }

        WithRuntimeAssembly(assembly => WithPluginLog(assembly, new System.Collections.Generic.List<string>(), () =>
        {
            const BindingFlags hidden = BindingFlags.Static | BindingFlags.NonPublic;
            var compat = assembly.GetType("SailwindCoop.Sync.EconomyOverhaulCompat", true);
            var coopType = assembly.GetType("SailwindCoop.Runtime.CoopBehaviour", true);
            var sessionType = assembly.GetType("SailwindCoop.Runtime.DedicatedClientSession", true);
            var authorityType = assembly.GetType("SailwindCoop.Sync.CoopSessionContext", true);
            var instance = coopType.GetProperty("Instance");
            object previous = instance.GetValue(null);
            bool Allowed(string guard) => (bool)compat.GetMethod(guard, hidden).Invoke(null, null);
            bool AllowedText(string guard, out string text)
            {
                var args = new object[] { null };
                bool result = (bool)compat.GetMethod(guard, hidden).Invoke(null, args);
                text = (string)args[0];
                return result;
            }
            try
            {
                object coop = FormatterServices.GetUninitializedObject(coopType);
                instance.SetValue(null, coop);
                Assert(Allowed("GuardNativeRentalAction") && Allowed("GuardNativeRentalChange") &&
                    AllowedText("GuardRentalRefusal", out _) && AllowedText("GuardRentalPledge", out _),
                    "a solo world keeps the mod's own rentals");

                object session = Activator.CreateInstance(sessionType, Activator.CreateInstance(authorityType), null, null, null);
                var state = sessionType.GetProperty("State");
                state.GetSetMethod(true).Invoke(session, new[] { Enum.Parse(state.PropertyType, "Playing") });
                coopType.GetProperty("Dedicated").GetSetMethod(true).Invoke(coop, new[] { session });
                Assert(!Allowed("GuardNativeRentalAction") && !Allowed("GuardNativeRentalChange") &&
                    !AllowedText("GuardRentalRefusal", out string reason) && reason.Contains("Dedicated"),
                    "a server world must refuse a rental it cannot settle");
            }
            finally { instance.SetValue(null, previous); }
        }));
    }
}
