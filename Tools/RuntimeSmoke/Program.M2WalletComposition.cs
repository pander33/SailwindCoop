using System;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using Mono.Cecil;

internal static partial class Program
{
    private static void VerifyM2WalletComposition()
    {
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var module = plugin.MainModule;
        var wallet = module.GetType("SailwindCoop.Sync.WalletSync");
        var awake = module.GetType("SailwindCoop.Runtime.CoopBehaviour").Methods.Single(m => m.Name == "Awake");
        var actualCtor = awake.Body.Instructions.Select(i => i.Operand).OfType<MethodReference>()
            .Single(m => m.DeclaringType.FullName == wallet.FullName && m.Name == ".ctor");
        MethodDefinition Find(string name) => wallet.Methods.Single(m => m.Name == name);
        static bool Calls(MethodDefinition m, string owner, string name) =>
            m.Body.Instructions.Select(i => i.Operand).OfType<MethodReference>()
                .Any(call => call.DeclaringType.Name == owner && call.Name == name);
        Assert(actualCtor.Parameters.Count == 0 &&
            Calls(Find("get_ClassicTransport"), "WalletSync", "get_InWorldServerScene") &&
            Calls(Find("SendOffer"), "DedicatedClientSession", "SendHandOffer") &&
            Calls(Find("OnWalletState"), "WalletSync", "ApplyDedicatedSnapshot") &&
            Calls(Find("CanConfirmHandTransfer"), "MoneyOfferTerms", "AllowsTake"),
            "standalone wallet construction must not replace the real canonical and exact hand-off routes");

        WithRuntimeAssembly(asm =>
        {
            const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;
            var type = asm.GetType(wallet.FullName, true);
            var coopType = asm.GetType("SailwindCoop.Runtime.CoopBehaviour", true);
            var dedType = asm.GetType("SailwindCoop.Runtime.DedicatedClientSession", true);
            var carrierType = asm.GetType("SailwindCoop.Net.CoopNet", true);
            var msgType = asm.GetType("SailwindCoop.Net.WalletStateMsg", true);
            var gold = Type.GetType("PlayerGold, Assembly-CSharp", true).GetField("currency");
            var playing = Type.GetType("GameState, Assembly-CSharp", true).GetField("playing");
            var current = coopType.GetProperty("Instance");
            var singleton = type.GetProperty("Instance");
            var oldCurrent = current.GetValue(null);
            var oldWallet = singleton.GetValue(null);
            var oldGold = gold.GetValue(null);
            var oldPlaying = playing.GetValue(null);
            object coop = FormatterServices.GetUninitializedObject(coopType);
            var context = Activator.CreateInstance(asm.GetType("SailwindCoop.Sync.CoopSessionContext", true));
            object ded = Activator.CreateInstance(dedType, context, null, null, null);
            object carrier = FormatterServices.GetUninitializedObject(carrierType);
            coopType.GetProperty("Dedicated").SetValue(coop, ded);
            var state = dedType.GetProperty("State");
            var caps = dedType.GetProperty("SupportsExactMoneyOffers", Hidden);
            var exact = type.GetMethod("UsesExactOffer", Hidden);
            var legacy = type.GetProperty("ClassicTransport", Hidden);
            var role = carrierType.GetProperty("Role");
            var features = carrierType.GetProperty("HostModFeatures", Hidden);
            var balances = new[] { 70, 5, 6, 8 };
            void Phase(string value) => state.SetValue(ded, Enum.Parse(state.PropertyType, value));
            try
            {
                current.SetValue(null, coop);
                playing.SetValue(null, true);
                gold.SetValue(null, balances);
                var sync = Activator.CreateInstance(type, nonPublic: true);
                var overlay = Activator.CreateInstance(type, new[] { carrier });
                role.SetValue(carrier, Enum.Parse(role.PropertyType, "Client"));
                features.SetValue(carrier, Enum.Parse(features.PropertyType, "ClassicExactMoneyOffers"));
                caps.SetValue(ded, true);
                Phase("Playing");
                Assert(!(bool)exact.Invoke(sync, null) && legacy.GetValue(overlay) == null,
                    "provisional Playing may not use exact offers or fall back to Classic");
                dedType.GetField("_joinCommitted", Hidden).SetValue(ded, true);
                Assert((bool)exact.Invoke(sync, null) && legacy.GetValue(overlay) == null,
                    "negotiated actual WorldServer offers are exact without any Classic carrier");

                object authoritative = Activator.CreateInstance(msgType);
                msgType.GetField("Currency").SetValue(authoritative, new[] { 50, 7, 9, 10 });
                type.GetMethod("OnWalletState").Invoke(sync, new[] { authoritative });
                Assert(balances.SequenceEqual(new[] { 50, 7, 9, 10 }) &&
                    ((int[])type.GetField("_dedicatedBaseline", Hidden).GetValue(sync)).SequenceEqual(balances),
                    "the live wallet ingress projects the server's canonical personal balance and resets its baseline");

                Phase("WaitingCatchUp");
                Assert(!(bool)exact.Invoke(overlay, null) && legacy.GetValue(overlay) == null,
                    "catch-up cannot inherit exact offers from the Classic carrier");
                Phase("Failed");
                coopType.GetField("_loadedDedicatedWorldCopy", Hidden).SetValue(coop, true);
                Assert(!(bool)exact.Invoke(overlay, null) && legacy.GetValue(overlay) == null &&
                    (string)type.GetMethod("Give").Invoke(overlay, new object[] { 41u, 0, 10 }) == "No active session" &&
                    balances[0] == 50,
                    "a retained world copy cannot fall back to a local debit or Classic offers");
                coopType.GetField("_loadedDedicatedWorldCopy", Hidden).SetValue(coop, false);
                Phase("Idle");
                Assert((bool)exact.Invoke(overlay, null) && ReferenceEquals(carrier, legacy.GetValue(overlay)) &&
                    !(bool)exact.Invoke(sync, null),
                    "only an explicit Classic client outside the protected scene can opt into old exact offers");
            }
            finally
            {
                current.SetValue(null, oldCurrent);
                singleton.SetValue(null, oldWallet);
                gold.SetValue(null, oldGold);
                playing.SetValue(null, oldPlaying);
            }
        });
    }
}