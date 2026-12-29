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
            var install = plugin.MainModule.Types.Single(t => t.Name == "EconomyOverhaulCompat").Methods
                .Single(m => m.Name == "GuardNativeRentals");
            var calls = install.Body.Instructions.Select(i => i.Operand as MethodReference)
                .Where(m => m != null).Select(m => m.Name).ToArray();
            Assert(!calls.Contains("TryCarrierFeeIdentity") && !calls.Contains("Sha256File") &&
                calls.Contains("RegisterReleasedRentalGuards"),
                "rental guard installation must identify the EO DLL, not require the 1.0.2 game/price-grid fingerprint");
        }

        WithRuntimeAssembly(assembly => WithPluginLog(assembly, new System.Collections.Generic.List<string>(), () =>
        {
            const BindingFlags hidden = BindingFlags.Static | BindingFlags.NonPublic;
            var compat = assembly.GetType("SailwindCoop.Sync.EconomyOverhaulCompat", true);
            var bind = compat.GetMethod("RegisterReleasedRentalGuards", hidden);
            var registered = new System.Collections.Generic.Dictionary<string, string>(StringComparer.Ordinal);
            Action<string, string> record = (method, guard) => registered.Add(method, guard);
            void Register(Version version) => bind.Invoke(null, new object[] { version, record });
            Register(null);
            Register(new Version(1, 2, 3, 0));
            Assert(registered.Count == 0, "pre-1.2.4 EO versions must not be patched");
            Register(new Version(1, 2, 4, 0));
            Assert(registered.Count == 9 && registered["get_Current"] == "GuardNativeRentalChange" &&
                new[] { "Rent", "Return" }.All(s => registered[s] == "GuardNativeRentalAction") &&
                new[] { "ForcedEnd", "Bankruptcy", "Sank", "SinkAndCharge", "TakenByLender", "EndForUninstall" }
                    .All(s => registered[s] == "GuardNativeRentalChange"),
                "all direct and involuntary mutators from EO 1.2.4+ need the correct guard");
            foreach (var ver in new[] { new Version(1, 2, 5, 0), new Version(1, 3, 3, 0), new Version(1, 3, 4, 0) })
            {
                registered.Clear();
                Register(ver);
                Assert(registered.Count == 9 && registered["get_Current"] == "GuardNativeRentalChange" && registered["Rent"] == "GuardNativeRentalAction" &&
                    registered["Sank"] == "GuardNativeRentalChange", ver + " must guard all eight mutation entries and the solo lease projection");
            }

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

                // A failed/lost link can leave the replicated scene installed until teardown completes.
                state.GetSetMethod(true).Invoke(session, new[] { Enum.Parse(state.PropertyType, "Failed") });
                var copiedScene = coopType.GetField("_loadedDedicatedWorldCopy", BindingFlags.Instance | BindingFlags.NonPublic);
                copiedScene.SetValue(coop, true);
                Assert(!Allowed("GuardNativeRentalAction") && !Allowed("GuardNativeRentalChange") &&
                    !AllowedText("GuardRentalRefusal", out _),
                    "a disconnected server scene must not settle an EO rental as solo");
                copiedScene.SetValue(coop, false);
                Assert(Allowed("GuardNativeRentalAction") && Allowed("GuardNativeRentalChange") &&
                    AllowedText("GuardRentalRefusal", out _), "release native rentals after returning to true solo");
            }
            finally { instance.SetValue(null, previous); }
        }));
    }
}
